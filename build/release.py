#!/usr/bin/env python3
"""Plans and checks the release of one Route66 component, from its tag: <component>/v<semantic version>.

Each library declares its component in its project file (<Route66Component>), so this script finds a component's
projects, and the components they depend on, there. A component is released with the version in its tag; every other
component it depends on goes into its packages' dependencies at that component's latest release.

  release.py plan <tag>                 Prints the release: component, version, versions and projects; in GitHub Actions,
                                        also as the step's outputs and summary. Fails when a component it depends on has
                                        no release yet, or has changed since it was released, or is a prerelease under a
                                        stable release.
  release.py verify <tag> <directory>   Checks the packages packed into directory: one for each of the component's
                                        projects, at the tag's version, with every Route66 dependency at its planned
                                        version. With --online, also that those dependencies are on nuget.org.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path
from xml.etree import ElementTree

REPOSITORY = Path(__file__).resolve().parent.parent
SOURCE = REPOSITORY / "src"

# The pattern semver.org gives for a semantic version.
SEMANTIC_VERSION = (
    r"(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)"
    r"(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?"
    r"(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?"
)
TAG = re.compile(rf"^(?P<component>[a-z0-9-]+)/v(?P<version>{SEMANTIC_VERSION})$")
VERSION = re.compile(rf"^{SEMANTIC_VERSION}$")


class ReleaseError(Exception):
    pass


@dataclass(frozen=True)
class Project:
    name: str
    path: Path
    component: str
    references: tuple[str, ...]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    plan_command = commands.add_parser("plan")
    plan_command.add_argument("tag")
    verify_command = commands.add_parser("verify")
    verify_command.add_argument("tag")
    verify_command.add_argument("directory", type=Path)
    verify_command.add_argument("--online", action="store_true", help="also check that dependencies are on nuget.org")
    arguments = parser.parse_args()

    try:
        release = plan(arguments.tag)
        if arguments.command == "plan":
            write_plan(release)
        else:
            verify(release, arguments.directory, arguments.online)
    except ReleaseError as error:
        print(f"::error::{error}")
        return 1

    return 0


def plan(tag: str) -> dict[str, str]:
    match = TAG.match(tag)
    if match is None:
        raise ReleaseError(f'"{tag}" isn\'t a release tag. Release tags are <component>/v<semantic version>, such as core/v1.2.0.')

    component, version = match["component"], match["version"]
    projects = read_projects()
    components = sorted({project.component for project in projects.values()})
    if component not in components:
        raise ReleaseError(f'"{component}" isn\'t a component. The components are: {", ".join(components)}.')

    versions = {component: version}
    for dependency in sorted(dependencies_of(component, projects)):
        dependency_tag, dependency_version = latest_release(dependency)
        if not is_prerelease(version) and is_prerelease(dependency_version):
            raise ReleaseError(
                f"{tag} is a stable release, but the {dependency} component it depends on was last released as a prerelease, "
                f"{dependency_tag}. Release a stable {dependency} first.")

        changed = changed_since(dependency_tag, [project for project in projects.values() if project.component == dependency])
        if changed:
            raise ReleaseError(
                f"{dependency}, which {component} depends on, has changed since {dependency_tag}: {', '.join(changed)}. "
                f"Release {dependency} first, then tag {component} again, so that its packages depend on a published {dependency}.")

        versions[dependency] = dependency_version

    component_projects = sorted(project.path.relative_to(REPOSITORY).as_posix() for project in projects.values() if project.component == component)
    return {
        "component": component,
        "version": version,
        "versions": " ".join(f"{name}={versions[name]}" for name in sorted(versions)),
        "projects": " ".join(component_projects),
    }


# To the step's outputs when run in GitHub Actions, so that errors printed to standard output still reach the log.
def write_plan(release: dict[str, str]) -> None:
    lines = [f"{name}={value}" for name, value in release.items()]
    print("\n".join(lines))
    if "GITHUB_OUTPUT" in os.environ:
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as outputs:
            outputs.write("\n".join(lines) + "\n")

    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write(
                f"### Releasing {release['component']} {release['version']}\n\n"
                f"Versions, with the components it depends on: `{release['versions']}`\n\n"
                f"Projects: {', '.join(f'`{Path(project).stem}`' for project in release['projects'].split())}\n")


def verify(release: dict[str, str], directory: Path, online: bool) -> None:
    projects = read_projects()
    planned = dict(entry.split("=", 1) for entry in release["versions"].split())
    expected_ids = {project.name for project in projects.values() if project.component == release["component"]}

    packages = {}
    for package in sorted(directory.glob("*.nupkg")):
        package_id, package_version, dependencies, has_license = read_nuspec(package)
        packages[package_id] = package_version
        if package_version != release["version"]:
            raise ReleaseError(f"{package.name} is version {package_version}, not {release['version']}.")

        for dependency_id, dependency_version in dependencies:
            if dependency_id not in projects:
                continue

            dependency_component = projects[dependency_id].component
            if dependency_version != planned.get(dependency_component):
                raise ReleaseError(
                    f"{package_id} depends on {dependency_id} {dependency_version}, but the plan has {dependency_component} at "
                    f"{planned.get(dependency_component)}.")

            if online and dependency_component != release["component"] and not is_on_nuget_org(dependency_id, dependency_version):
                raise ReleaseError(
                    f"{package_id} depends on {dependency_id} {dependency_version}, which isn't on nuget.org yet. If that "
                    f"release is still running, re-run this job once it has published.")

        if not has_license:
            print(f"::warning::{package.name} has no licence. Without one, nobody may legally use it; see Releasing in the README.")

        print(f"{package_id} {package_version}: {', '.join(f'{name} {version}' for name, version in dependencies) or 'no dependencies'}")

    missing = expected_ids - packages.keys()
    unexpected = packages.keys() - expected_ids
    if missing or unexpected:
        raise ReleaseError(f"Expected packages {sorted(expected_ids)}, found {sorted(packages)}.")


def read_projects() -> dict[str, Project]:
    projects = {}
    for path in sorted(SOURCE.glob("*/*.csproj")):
        content = path.read_text(encoding="utf-8-sig")
        component = re.search(r"<Route66Component>([^<]+)</Route66Component>", content)
        if component is None:
            continue

        references = tuple(Path(reference.replace("\\", "/")).stem for reference in re.findall(r'<ProjectReference Include="([^"]+)"', content))
        projects[path.stem] = Project(path.stem, path, component[1].strip(), references)

    return projects


# The other components a component's projects reference, directly or through other components.
def dependencies_of(component: str, projects: dict[str, Project]) -> set[str]:
    found: set[str] = set()
    pending = [project for project in projects.values() if project.component == component]
    seen = set()
    while pending:
        project = pending.pop()
        if project.name in seen:
            continue

        seen.add(project.name)
        for reference in project.references:
            referenced = projects.get(reference)
            if referenced is None:
                continue

            if referenced.component != component:
                found.add(referenced.component)

            pending.append(referenced)

    return found


def latest_release(component: str) -> tuple[str, str]:
    tags = git("tag", "--list", f"{component}/v*", "--merged", "HEAD").split()
    releases = [(tag, match["version"]) for tag in tags if (match := TAG.match(tag)) is not None]
    if not releases:
        raise ReleaseError(f"The {component} component has never been released (there's no {component}/v* tag behind this commit). Release it first.")

    latest = releases[0]
    for release in releases[1:]:
        if compare_versions(release[1], latest[1]) > 0:
            latest = release

    return latest


# The paths of the component's projects that differ from the release, ignoring their READMEs.
def changed_since(tag: str, projects: list[Project]) -> list[str]:
    pathspecs = []
    for project in projects:
        directory = project.path.parent.relative_to(REPOSITORY).as_posix()
        pathspecs += [directory, f":(exclude){directory}/README.md"]

    return git("diff", "--name-only", tag, "HEAD", "--", *pathspecs).split()


def read_nuspec(package: Path) -> tuple[str, str, list[tuple[str, str]], bool]:
    with zipfile.ZipFile(package) as archive:
        nuspec_name = next(name for name in archive.namelist() if name.endswith(".nuspec") and "/" not in name)
        root = ElementTree.fromstring(archive.read(nuspec_name))

    namespace = {"n": root.tag[1:].split("}")[0]} if root.tag.startswith("{") else {"n": ""}
    metadata = root.find("n:metadata", namespace)
    dependencies = [
        (dependency.get("id", ""), dependency.get("version", ""))
        for dependency in metadata.iterfind(".//n:dependency", namespace)
    ]

    return (
        metadata.findtext("n:id", namespaces=namespace),
        metadata.findtext("n:version", namespaces=namespace),
        dependencies,
        metadata.find("n:license", namespace) is not None,
    )


def is_on_nuget_org(package_id: str, version: str) -> bool:
    url = f"https://api.nuget.org/v3-flatcontainer/{package_id.lower()}/index.json"
    try:
        with urllib.request.urlopen(url, timeout=30) as response:
            published = json.load(response).get("versions", [])
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return False
        raise

    return version.lower() in published


def is_prerelease(version: str) -> bool:
    return VERSION.match(version)[4] is not None


# Semantic version precedence: numbers first; then a prerelease comes before its release, and prerelease identifiers
# compare numerically when they're numbers and alphabetically otherwise. Build metadata doesn't count.
def compare_versions(left: str, right: str) -> int:
    left_match, right_match = VERSION.match(left), VERSION.match(right)
    left_numbers = tuple(int(left_match[index]) for index in (1, 2, 3))
    right_numbers = tuple(int(right_match[index]) for index in (1, 2, 3))
    if left_numbers != right_numbers:
        return -1 if left_numbers < right_numbers else 1

    left_prerelease, right_prerelease = left_match[4], right_match[4]
    if left_prerelease == right_prerelease:
        return 0
    if left_prerelease is None:
        return 1
    if right_prerelease is None:
        return -1

    for left_identifier, right_identifier in zip(left_prerelease.split("."), right_prerelease.split(".")):
        if left_identifier == right_identifier:
            continue
        if left_identifier.isdigit() and right_identifier.isdigit():
            return -1 if int(left_identifier) < int(right_identifier) else 1
        if left_identifier.isdigit() != right_identifier.isdigit():
            return -1 if left_identifier.isdigit() else 1
        return -1 if left_identifier < right_identifier else 1

    left_count, right_count = len(left_prerelease.split(".")), len(right_prerelease.split("."))
    return 0 if left_count == right_count else (-1 if left_count < right_count else 1)


def git(*arguments: str) -> str:
    return subprocess.run(["git", *arguments], cwd=REPOSITORY, check=True, capture_output=True, text=True).stdout


if __name__ == "__main__":
    sys.exit(main())
