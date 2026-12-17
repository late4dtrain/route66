#!/usr/bin/env python3
"""Plans and checks the release of one Route66 component, from its tag: <component>/v<semantic version>.

Each library declares its component in its project file (<Route66Component>), so this script finds a component's
projects, and the components they depend on, there. A component is released with the version in its tag; every other
component it depends on goes into its packages' dependencies at that component's latest release.

  release.py check                      Checks the project and component graphs offline, without release tags.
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
import posixpath
import re
import subprocess
import sys
import urllib.error
import urllib.request
import zipfile
from dataclasses import dataclass
from graphlib import CycleError, TopologicalSorter
from pathlib import Path
from xml.etree import ElementTree

REPOSITORY = Path(__file__).resolve().parent.parent
SOURCE = REPOSITORY / "src"
PREFIX = "Late4dTrain.Route66."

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
    linked_inputs: tuple[str, ...]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check")
    plan_command = commands.add_parser("plan")
    plan_command.add_argument("tag")
    verify_command = commands.add_parser("verify")
    verify_command.add_argument("tag")
    verify_command.add_argument("directory", type=Path)
    verify_command.add_argument("--online", action="store_true", help="also check that dependencies are on nuget.org")
    arguments = parser.parse_args()

    try:
        if arguments.command == "check":
            projects = read_projects()
            components = {project.component for project in projects.values()}
            print(f"Checked {len(projects)} packages in {len(components)} release components.")
            return 0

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
    verify_packages(directory, projects, planned, expected_ids, online)


def verify_packages(directory: Path, projects: dict[str, Project], planned: dict[str, str],
                    expected_ids: set[str], online: bool) -> None:
    packages = set()
    for package in sorted(directory.glob("*.nupkg")):
        package_id, package_version, dependencies, has_license = read_nuspec(package)
        if package_id not in expected_ids or package_id in packages:
            raise ReleaseError(f"Unexpected or duplicate package {package_id} in {package.name}.")
        packages.add(package_id)
        project = projects[package_id]
        expected_version = planned[project.component]
        if package_version != expected_version:
            raise ReleaseError(f"{package.name} is version {package_version}, not {expected_version}.")

        actual = sorted(name for name, _ in dependencies if name.lower().startswith(PREFIX.lower()))
        if actual != sorted(project.references):
            raise ReleaseError(f"{package_id} should depend on {sorted(project.references)}, found {actual}.")

        for dependency_id, dependency_version in dependencies:
            if dependency_id not in projects:
                continue

            dependency_component = projects[dependency_id].component
            if dependency_version != planned.get(dependency_component):
                raise ReleaseError(
                    f"{package_id} depends on {dependency_id} {dependency_version}, but the plan has {dependency_component} at "
                    f"{planned.get(dependency_component)}.")

            if online and dependency_component != project.component and not is_on_nuget_org(dependency_id, dependency_version):
                raise ReleaseError(
                    f"{package_id} depends on {dependency_id} {dependency_version}, which isn't on nuget.org yet. If that "
                    f"release is still running, re-run this job once it has published.")

        if not has_license:
            print(f"::warning::{package.name} has no licence. Without one, nobody may legally use it; see Releasing in the README.")

        print(f"{package_id} {package_version}: {', '.join(f'{name} {version}' for name, version in dependencies) or 'no dependencies'}")

    if packages != expected_ids:
        raise ReleaseError(f"Expected packages {sorted(expected_ids)}, found {sorted(packages)}.")


def read_projects() -> dict[str, Project]:
    projects = {}
    for path in sorted(SOURCE.glob("*/*.csproj")):
        try:
            root = ElementTree.parse(path).getroot()
        except ElementTree.ParseError as error:
            raise ReleaseError(f"Cannot parse {path.name}: {error}") from error

        if root.findtext("PropertyGroup/IsPackable", "").strip().lower() == "false":
            if root.find("PropertyGroup/Route66Component") is not None:
                raise ReleaseError(f"Non-packable {path.name} declares a release component.")
            continue

        component = root.findtext("PropertyGroup/Route66Component", "").strip()
        if len(root.findall("PropertyGroup/Route66Component")) != 1 or not re.fullmatch("[a-z0-9-]+", component):
            raise ReleaseError(f"{path.name} needs one valid Route66Component.")
        if not path.stem.startswith(PREFIX) or root.findtext("PropertyGroup/PackageId", path.stem) != path.stem:
            raise ReleaseError(f"{path.name} must name its Route66 package.")
        if path.parent.name != path.stem:
            raise ReleaseError(f"Expected {path.name} inside a directory called {path.stem}.")
        for field in ("Description", "PackageTags"):
            if not root.findtext(f"PropertyGroup/{field}", "").strip():
                raise ReleaseError(f"Missing {field} in {path.name}.")

        # The repository uses literal, unconditional project references. Never guess which package
        # would result from a conditional reference, a property expression or a private dependency.
        references = []
        linked_inputs = []
        for group in root.iter("ItemGroup"):
            for item in group:
                include = item.get("Include", "").replace("\\", "/")
                if item.tag == "PackageReference" and include.lower().startswith(PREFIX.lower()):
                    raise ReleaseError(f"Use a ProjectReference for {include} in {path.name}.")
                if item.tag == "ProjectReference":
                    name = Path(include).stem
                    if (set(item.attrib) != {"Include"} or len(item) or group not in root
                            or "Condition" in group.attrib or include != f"../{name}/{name}.csproj"):
                        raise ReleaseError(f"Unsupported ProjectReference '{include}' in {path.name}.")
                    if name in references:
                        raise ReleaseError(f"Duplicate reference to {name} in {path.name}.")
                    references.append(name)
                if item.tag == "Compile" and include:
                    # Keep the glob itself. Expanding it against today's files misses deletions.
                    relative = posixpath.normpath(f"{path.parent.name}/{include}")
                    if relative.startswith("../") or include.startswith("/") or any(c in include for c in "$@%;:[]"):
                        raise ReleaseError(f"Unsupported Compile input '{include}' in {path.name}.")
                    linked_inputs.append(f":(glob)src/{relative}")

        projects[path.stem] = Project(path.stem, path, component, tuple(references), tuple(linked_inputs))

    if not projects:
        raise ReleaseError("No packable Route66 projects found.")
    components = {project.component: set() for project in projects.values()}
    for project in projects.values():
        for reference in project.references:
            if reference not in projects:
                raise ReleaseError(f"{project.name} references unknown or unpackaged project {reference}.")
            dependency = projects[reference].component
            if dependency != project.component:
                components[project.component].add(dependency)

    try:
        TopologicalSorter({name: p.references for name, p in projects.items()}).prepare()
        TopologicalSorter(components).prepare()
    except CycleError as error:
        raise ReleaseError(f"Release dependency cycle: {' -> '.join(error.args[1])}.") from error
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
            referenced = projects[reference]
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
    pathspecs = ["LICENSE", "src/Directory.Build.props", "src/Directory.Build.targets"]
    for project in projects:
        directory = project.path.parent.relative_to(REPOSITORY).as_posix()
        pathspecs += [directory, f":(exclude){directory}/README.md"]
        pathspecs.extend(project.linked_inputs)

    return git("diff", "--name-only", tag, "HEAD", "--", *pathspecs).splitlines()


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
