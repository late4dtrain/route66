#!/usr/bin/env python3
"""Plan and verify a Route66 release offline.

One tag such as v1.0.0-beta.1 sets the version of every package and every Route66 dependency.

  release.py check                      Check the project and component graphs.
  release.py plan <tag>                 Print version, projects and package_ids in dependency order.
  release.py verify <tag> <directory>   Check the full set of NuGet packages and symbols against the graph.
"""

from __future__ import annotations

import argparse
import os
import posixpath
import re
import sys
import zipfile
import zlib
from dataclasses import dataclass
from graphlib import CycleError, TopologicalSorter
from pathlib import Path
from xml.etree import ElementTree

REPOSITORY = Path(__file__).resolve().parent.parent
SOURCE = REPOSITORY / "src"
PREFIX = "Late4dTrain.Route66."

# SemVer without build metadata, which NuGet ignores when identifying a package.
NUMBER = r"(?:0|[1-9][0-9]*)"
IDENTIFIER = rf"(?:{NUMBER}|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)"
TAG = re.compile(rf"v{NUMBER}\.{NUMBER}\.{NUMBER}(?:-{IDENTIFIER}(?:\.{IDENTIFIER})*)?")
PACKAGE_ID = re.compile(rf"{re.escape(PREFIX)}[A-Za-z0-9]+(?:[._-][A-Za-z0-9]+)*")


class ReleaseError(Exception):
    pass


@dataclass(frozen=True)
class Project:
    name: str
    path: Path
    component: str
    references: tuple[str, ...]
    linked_inputs: tuple[str, ...]
    framework: str


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check")
    plan_command = commands.add_parser("plan")
    plan_command.add_argument("tag")
    verify_command = commands.add_parser("verify")
    verify_command.add_argument("tag")
    verify_command.add_argument("directory", type=Path)
    arguments = parser.parse_args()

    try:
        if arguments.command == "check":
            projects = read_projects()
            components = {project.component for project in projects.values()}
            print(f"Checked {len(projects)} packages in {len(components)} components.")
        elif arguments.command == "plan":
            write_plan(plan(arguments.tag))
        else:
            verify_packages(arguments.directory, read_projects(), release_version(arguments.tag))
    except ReleaseError as error:
        print(f"::error::{error}")
        return 1

    return 0


def release_version(tag: str) -> str:
    if not TAG.fullmatch(tag):
        raise ReleaseError("Expected a release tag such as v1.2.0 or v1.2.0-beta.1 without build metadata.")
    version = tag[1:]
    # The SDK derives AssemblyVersion from the numeric part of Version.
    if any(len(part) > 5 or int(part) > 65534 for part in version.partition("-")[0].split(".")):
        raise ReleaseError("Each .NET assembly version component must be between 0 and 65534.")
    return version


def plan(tag: str) -> dict[str, str]:
    version = release_version(tag)
    projects = read_projects()
    return {
        "version": version,
        "projects": " ".join(p.path.relative_to(REPOSITORY).as_posix() for p in projects.values()),
        "package_ids": " ".join(projects),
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
            ids = release["package_ids"].split()
            summary.write(f"### Route66 {release['version']} ({len(ids)} packages)\n\n")
            for name in ids:
                summary.write(f"- `{name}`\n")


def verify_packages(directory: Path, projects: dict[str, Project], version: str) -> None:
    if not directory.is_dir():
        raise ReleaseError(f"Missing package directory {directory}.")

    expected = {
        f"{project.name}.{version}{suffix}": project
        for project in projects.values() for suffix in (".nupkg", ".snupkg")
    }
    # Actions uploads this entire directory. Reject side files, subdirectories and links.
    actual = set()
    for entry in directory.iterdir():
        if entry.is_symlink() or not entry.is_file():
            raise ReleaseError("The release directory must contain only regular package files.")
        actual.add(entry.name)
    if actual != expected.keys():
        raise ReleaseError(
            f"Missing packages {sorted(expected.keys() - actual)}, unexpected files: {len(actual - expected.keys())}.")

    for filename, project in expected.items():
        verify_package(directory / filename, project, version)
    print(f"Verified {len(projects)} packages and their symbols at {version}.")


def verify_package(package: Path, project: Project, version: str) -> None:
    symbols = package.suffix == ".snupkg"
    payload = project.name + (".pdb" if symbols else ".dll")
    expected_path = f"lib/{project.framework}/{payload}"
    try:
        with zipfile.ZipFile(package) as archive:
            names = archive.namelist()
            if len(names) != len(set(names)):
                raise ReleaseError(f"Duplicate archive entries in {package.name}.")
            manifest = project.name + ".nuspec"
            # Only the SDK's package metadata and the reviewed public files may ship.
            expected = {manifest, expected_path, "[Content_Types].xml", "_rels/.rels",
                        "package/services/metadata/core-properties/nuget.psmdcp"}
            if not symbols:
                expected.update({"LICENSE", "README.md"})
            if set(names) != expected:
                raise ReleaseError(f"Missing or unexpected archive contents in {package.name}.")
            root = ElementTree.fromstring(archive.read(manifest))
            # Read the whole entry to check its CRC and the PE or portable PDB signature.
            if not archive.read(expected_path).startswith(b"BSJB" if symbols else b"MZ"):
                raise ReleaseError(f"Invalid {expected_path} in {package.name}.")
    except (OSError, zipfile.BadZipFile, zlib.error, ElementTree.ParseError) as error:
        raise ReleaseError(f"Cannot read {package.name}: {error}") from error

    sections = root.findall("{*}metadata")
    if len(sections) != 1:
        raise ReleaseError(f"Expected one metadata element in {package.name}.")
    metadata = sections[0]
    if ([item.text for item in metadata.findall("{*}id")] != [project.name]
            or [item.text for item in metadata.findall("{*}version")] != [version]):
        raise ReleaseError(f"{package.name} must declare {project.name} {version}.")

    # Both SDK-generated manifests carry the direct dependency graph. The symbols manifest omits the licence.
    actual = sorted((dep.get("id", ""), dep.get("version", "")) for dep in metadata.iterfind(".//{*}dependency")
                    if dep.get("id", "").lower().startswith(PREFIX.lower()))
    expected = sorted((reference, version) for reference in project.references)
    if actual != expected:
        raise ReleaseError(f"{package.name} should depend on {expected}, found {actual}.")

    if symbols:
        if metadata.find("{*}packageTypes/{*}packageType[@name='SymbolsPackage']") is None:
            raise ReleaseError(f"Missing SymbolsPackage type in {package.name}.")
    elif metadata.findtext("{*}license[@type='expression']") != "MIT":
        raise ReleaseError(f"Expected the MIT licence expression in {package.name}.")


def read_projects() -> dict[str, Project]:
    """Read the validated package graph with dependencies before their consumers."""
    # Route66 libraries use one shared target with literal per-project overrides.
    try:
        defaults = ElementTree.parse(SOURCE / "Directory.Build.props")
    except (OSError, ElementTree.ParseError) as error:
        raise ReleaseError(f"Cannot read Directory.Build.props: {error}") from error
    default_framework = defaults.findtext("PropertyGroup/TargetFramework", "")
    projects = {}
    for path in sorted(SOURCE.glob("*/*.csproj"), key=lambda entry: entry.name):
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
        # Names and relative paths become space-separated workflow outputs.
        if not PACKAGE_ID.fullmatch(path.stem) or root.findtext("PropertyGroup/PackageId", path.stem) != path.stem:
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
                    # Preserve the literal glob for the shared source isolation checks.
                    relative = posixpath.normpath(f"{path.parent.name}/{include}")
                    if (relative == ".." or relative.startswith("../") or include.startswith("/")
                            or any(c in include for c in "$@%;:[]")):
                        raise ReleaseError(f"Unsupported Compile input '{include}' in {path.name}.")
                    linked_inputs.append(f":(glob)src/{relative}")

        framework = root.findtext("PropertyGroup/TargetFramework", default_framework).strip()
        if not framework or root.find("PropertyGroup/TargetFrameworks") is not None:
            raise ReleaseError(f"{path.name} must have one target framework.")
        projects[path.stem] = Project(path.stem, path, component, tuple(references), tuple(linked_inputs), framework)

    if not projects:
        raise ReleaseError("No packable Route66 projects found.")
    if len({name.lower() for name in projects}) != len(projects):
        raise ReleaseError("Package IDs must be unique ignoring case.")
    components = {project.component: set() for project in projects.values()}
    for project in projects.values():
        for reference in project.references:
            if reference not in projects:
                raise ReleaseError(f"{project.name} references unknown or unpackaged project {reference}.")
            dependency = projects[reference].component
            if dependency != project.component:
                components[project.component].add(dependency)

    try:
        order = TopologicalSorter({name: p.references for name, p in projects.items()}).static_order()
        ordered = {name: projects[name] for name in order}
        TopologicalSorter(components).prepare()
    except CycleError as error:
        raise ReleaseError(f"Release dependency cycle: {' -> '.join(error.args[1])}.") from error
    return ordered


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


if __name__ == "__main__":
    sys.exit(main())
