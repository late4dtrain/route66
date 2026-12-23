"""Online NuGet audit of restored solutions. Never persist command output or local feed paths."""

import json
import os
import re
import subprocess
import tempfile
from collections import deque
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree as ET


FEED = "https://api.nuget.org/v3/index.json"
SEVERITIES = {"low", "moderate", "high", "critical"}
BLOCKING = {"high", "critical"}


class AuditError(RuntimeError):
    """A missing, inconsistent or incomplete observation blocks certification."""


def require(condition, reason):
    if not condition:
        raise AuditError(reason)


def unique_fields(pairs):
    values = dict(pairs)
    require(len(values) == len(pairs), "Duplicate field in NuGet report")
    return values


def initialize(report):
    report.parent.mkdir(parents=True, exist_ok=True)
    report.write_text(json.dumps({"status": "incomplete", "feed": FEED,
                                  "utc": datetime.now(timezone.utc).isoformat()}) + "\n", encoding="utf-8")


def inventory(solution):
    """Use restored assets for coverage. NuGet omits clean frameworks in --vulnerable mode."""
    projects = {}
    for item in ET.parse(solution).iter("Project"):
        path = (solution.parent / item.attrib["Path"]).resolve()
        require(path.is_file() and path not in projects, "Missing or duplicated solution project")
        assets = json.loads((path.parent / "obj/project.assets.json").read_text(encoding="utf-8-sig"),
                            object_pairs_hook=unique_fields)
        require(Path(assets["project"]["restore"]["projectPath"]).resolve() == path, "Assets belong to a different project")
        require(not any(log["level"].lower() == "error" for log in assets.get("logs", [])),
                "Restore errors in project assets")
        targets = {}
        for tfm, framework in assets["project"]["frameworks"].items():
            nodes = assets["targets"][tfm]
            dependencies = {name.partition("/")[0].lower(): (name, node) for name, node in nodes.items()}
            roots = list(framework.get("dependencies", {}))
            references = assets["project"]["restore"]["frameworks"][tfm].get("projectReferences", {})
            roots.extend(Path(ref).stem for ref in references)
            # A failed restore can still leave an assets file and a path-only CLI
            # result. Check the edges as well as the presence of the target.
            required = {root.lower() for root in roots}
            required.update(child.lower() for node in nodes.values() for child in node.get("dependencies", {}))
            require(len(dependencies) == len(nodes) and required <= dependencies.keys(),
                    "Incomplete or ambiguous restored dependency graph")
            targets[tfm] = (dependencies, roots)
        require(targets, "Missing restored target")
        projects[path] = targets
    require(projects, "No projects to audit")
    return projects


def dependency_path(graph, package, version):
    nodes, roots = graph
    pending = deque((key.lower(), []) for key in roots)
    visited = set()
    while pending:
        key, path = pending.popleft()
        if key in visited or key not in nodes:
            continue
        visited.add(key)
        name, node = nodes[key]
        path = [*path, name]
        if key == package.lower() and name.partition("/")[2] == version:
            return path
        for child in node.get("dependencies", {}):
            pending.append((child.lower(), path))
    raise AuditError("Finding does not match the restored dependency graph")


def evaluate(data, projects):
    require(isinstance(data, dict) and type(data.get("version")) is int and data["version"] == 1
            and data.get("logs", []) == [],
            "Unexpected NuGet report or feed diagnostics")
    require(data.get("sources") == [FEED] and
            set(data.get("parameters", "").split()) == {"--include-transitive", "--vulnerable"},
            "Unverified audit source or flags")
    require(isinstance(data.get("projects"), list), "Missing NuGet project list")
    seen, findings, coverage = set(), [], []
    for project in data["projects"]:
        require(isinstance(project, dict) and project.keys() <= {"path", "frameworks", "logs"}
                and project.get("logs", []) == [], "Unexpected NuGet project or diagnostics")
        path = Path(project["path"]).resolve()
        require(path in projects and path not in seen, "Unexpected or duplicate NuGet project")
        seen.add(path)
        for tfm, (nodes, _) in projects[path].items():
            coverage.append({"project": path.name, "target": tfm,
                             "packages": sum(n["type"] == "package" for _, n in nodes.values())})
        if "frameworks" not in project:
            continue
        require(isinstance(project["frameworks"], list) and project["frameworks"], "Malformed target list")
        seen_targets = set()
        for framework in project["frameworks"]:
            tfm = framework["framework"]
            require(tfm in projects[path] and tfm not in seen_targets
                    and framework.keys() <= {"framework", "topLevelPackages", "transitivePackages"},
                    "Unknown, duplicated or malformed target")
            seen_targets.add(tfm)
            require(framework.get("topLevelPackages") or framework.get("transitivePackages"), "Empty finding")
            for section in ("topLevelPackages", "transitivePackages"):
                packages = framework.get(section, [])
                require(isinstance(packages, list), "Malformed package collection")
                for package in packages:
                    name, version = package["id"], package["resolvedVersion"]
                    route = dependency_path(projects[path][tfm], name, version)
                    alerts = package.get("vulnerabilities")
                    require(isinstance(alerts, list) and alerts, "Missing vulnerability details")
                    for alert in alerts:
                        severity = alert["severity"].lower()
                        url = alert["advisoryurl"]
                        require(severity in SEVERITIES and re.fullmatch(
                            r"https://github\.com/advisories/GHSA-[a-z0-9]{4}(-[a-z0-9]{4}){2}", url),
                            "Unknown severity or advisory")
                        findings.append({"project": path.name, "target": tfm, "package": name,
                                         "version": version, "path": route, "severity": severity,
                                         "advisory": url.rsplit("/", 1)[1], "url": url})
    require(seen == set(projects), "NuGet did not audit every project")
    return coverage, findings


def scan(solution, env):
    command = ["dotnet", "list", solution.name, "package", "--vulnerable", "--include-transitive",
               "--no-restore", "--format", "json", "--source", FEED]
    result = subprocess.run(command, cwd=solution.parent, env=env, capture_output=True, timeout=300,
                            text=True, encoding="utf-8-sig")
    require(result.returncode == 0 and not result.stderr.strip(), "NuGet audit failed or feed unavailable")
    return evaluate(json.loads(result.stdout, object_pairs_hook=unique_fields), inventory(solution))


def audit(report, solutions, runtime):
    initialize(report)
    result = json.loads(report.read_text(encoding="utf-8"))
    result.update(runtime=runtime, targets=[], findings=[])
    try:
        result["sdk"] = subprocess.check_output(["dotnet", "--version"], text=True, timeout=30).strip()
        # A previous HTTP cache hit must not mask an unavailable audit source.
        with tempfile.TemporaryDirectory(prefix="route66-nuget-audit-") as cache:
            env = dict(os.environ, DOTNET_CLI_UI_LANGUAGE="en-US", NUGET_HTTP_CACHE_PATH=cache)
            for solution in solutions:
                coverage, findings = scan(solution, env)
                result["targets"].extend(coverage)
                result["findings"].extend(findings)
        require(result["targets"], "Empty audit")
        result["status"] = "blocked" if any(
            item["severity"] in BLOCKING for item in result["findings"]) else "passed"
    except (AuditError, OSError, ValueError, TypeError, KeyError, AttributeError, ET.ParseError,
            subprocess.SubprocessError) as error:
        result["reason"] = str(error) if isinstance(error, AuditError) else "Incomplete feed, inventory or NuGet report"
    report.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"NuGet audit {result['status']} for {len(result['targets'])} targets, {len(result['findings'])} findings.")
    if result["status"] != "passed":
        raise AuditError(result.get("reason", "Unresolved high or critical vulnerabilities"))
