"""Run Phase 9A against disposable local services and an existing loopback Service Bus simulator."""

import argparse
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree as ET
from zipfile import ZipFile

import local_results
from local_services import BUS, Services, clean_env, simulator

ROOT = Path(__file__).resolve().parents[2]
SOLUTION = "src/Route66.slnx"
PYTHON = [sys.executable, "-B"]
ARTIFACTS = ROOT / "artifacts" / "phase9a"


def utc():
    return datetime.now(timezone.utc).isoformat()


def digest(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def save(path, value):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    tmp.replace(path)


def invoke(env, *cmd, timeout=1200):
    # Never stream process arguments, transport exceptions, test data or credential-bearing output.
    result = subprocess.run(cmd, env=env, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            timeout=timeout)
    output = result.stdout.decode("utf-8-sig", errors="replace")
    if result.returncode:
        for match in re.findall(r"(?m)^ *Failed ((?:Late4dTrain\.)?Route66\.[a-zA-Z0-9_.]+)", output):
            print("Failed test", match, file=sys.stderr)
        raise RuntimeError("A certification command failed")
    return output.strip()


def source(env):
    sha = invoke(env, "git", "rev-parse", "HEAD")
    if not re.fullmatch("[a-f0-9]{40}", sha):
        raise ValueError("A Git checkout is required")
    changes = invoke(env, "git", "status", "--porcelain", "--untracked-files=all", "--",
                     "src", "demo", ".github", "deploy", "global.json", "Directory.*", "NuGet.Config")
    if changes:
        raise ValueError("Freeze the runtime and deployment sources first")
    # The harness can be reviewed before it is committed. Fingerprint it independently.
    files = invoke(env, "git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--",
                   "build", ".github/scripts", "perf", "docs/operations").strip("\0").split("\0")
    hashes = {p: digest(ROOT / p) for p in sorted(files) if p.endswith((".py", ".cs", ".csproj", ".props",
                                                                      ".targets", ".yml", ".json"))}
    return {"revision": sha, "harness_sha256": hashlib.sha256(json.dumps(hashes, sort_keys=True).encode()).hexdigest()}


def dependency_graph():
    # Compare identities, versions and direct edges. Absolute package cache paths are machine-specific.
    graph = {}
    for item in ET.parse(ROOT / SOLUTION).iter("Project"):
        project = (ROOT / "src" / item.attrib["Path"]).resolve()
        assets = json.loads((project.parent / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        graph[project.name] = {target: {name: node.get("dependencies", {}) for name, node in entries.items()}
                               for target, entries in assets["targets"].items()}
    return hashlib.sha256(json.dumps(graph, sort_keys=True).encode()).hexdigest()


def package_manifest(pack, target):
    target.mkdir()
    versions = {}
    for package in sorted((pack / "feed").glob("*.nupkg")):
        with ZipFile(package) as archive:
            spec, = (n for n in archive.namelist() if n.endswith(".nuspec"))
            metadata = ET.fromstring(archive.read(spec)).find("{*}metadata")
            name = metadata.findtext("{*}id")
            version = metadata.findtext("{*}version")
            if (not name or name in versions or not version or
                    metadata.findtext("{*}license[@type='expression']") != "MIT"):
                raise ValueError("Package inventory does not match the release graph")
        copy = target / package.name
        shutil.copyfile(package, copy)
        versions[name] = {"version": version, "sha256": digest(copy)}
    if not versions:
        raise ValueError("Empty local feed")
    return versions


def build_and_test(env, output, state):
    for index in range(2):
        with stage(state, "restore-build-" + str(index + 1)) as evidence:
            invoke(env, "dotnet", "restore", SOLUTION, "--force", "--no-http-cache", "--nologo")
            graph = dependency_graph()
            if index and graph != state["steps"]["restore-build-1"]["graph_sha256"]:
                raise RuntimeError("Dependency resolution changed between restores")
            evidence["graph_sha256"] = graph
            invoke(env, "dotnet", "build", SOLUTION, "-c", "Release", "--no-restore", "--no-incremental",
                   "--nologo", "-m:3")
    with stage(state, "checks") as evidence:
        result = invoke(env, "dotnet", "format", SOLUTION, "--no-restore", "--verify-no-changes")
        evidence["format_workspace_warning"] = "warnings were encountered" in result.lower()
        invoke(env, *PYTHON, ".github/scripts/release.py", "check")
        tests = invoke(env, *PYTHON, "-m", "unittest", "discover", "-s", ".github/scripts", "-p", "test_*.py")
        count = re.search(r"Ran (\d+) tests?", tests)
        if not count or not int(count[1]) or "skipped=" in tests:
            raise ValueError("Incomplete release tooling tests")
        evidence["python_tests"] = int(count[1])
        for suffix in ("", "-v2"):
            fixtures = ROOT / "build/fixtures/broker_routes"
            invoke(env, *PYTHON, ".github/scripts/verify_broker_routes.py", fixtures / f"required{suffix}.json",
                   "--snapshot", fixtures / f"observed{suffix}.json")
    with stage(state, "components") as evidence:
        components = test_suite(env, output / "components", True)
        evidence.update(components)
        return components


def test_suite(env, directory, components):
    directory.mkdir()
    started = utc()
    filters = ["--filter", "Category!=Integration"] if components else []
    invoke(env, "dotnet", "test", SOLUTION, "-c", "Release", "--no-build", "-m:1", *filters,
           "--logger", "trx", "--results-directory", directory)
    if components:
        return local_results.validate(directory, local_results.utc(started))
    evidence = directory.parent / "coverage.json"
    invoke(env, *PYTHON, ".github/scripts/verify_azure_test_results.py", directory, "--integration", "--sql-server",
           "--local-since", started, "--evidence", evidence)
    return json.loads(evidence.read_text(encoding="utf-8"))


@contextmanager
def stage(state, name):
    print("Starting", name, flush=True)
    start = time.monotonic()
    result = {"started": utc(), "status": "incomplete"}
    state["steps"][name] = result
    try:
        yield result
        result["status"] = "passed"
    finally:
        result["seconds"] = round(time.monotonic() - start, 3)
        print(name, result["status"], result["seconds"], "s", flush=True)
        save(ARTIFACTS / state["run"] / "report.json", state)


def drill(state, output, name, run):
    directory = output / name
    directory.mkdir()
    with stage(state, name) as evidence:
        result = run(directory)
        if name == "performance" and isinstance(result, dict):
            evidence["tunedP99MissesMs"] = result.get("tunedP99MissesMs", {})
            if evidence["tunedP99MissesMs"]:
                print("Tuned effect p99 exceeds the objective in", ", ".join(evidence["tunedP99MissesMs"]), flush=True)
            evidence["capacity"] = result.get("capacity", "unverified")
            if state["profile"] == "extended" and evidence["capacity"] in ("failed", "inconclusive"):
                state["capacity"] = evidence["capacity"]
            if result.get("profile") != state["profile"] or (state["profile"] == "extended" and (
                    evidence["capacity"] != "passed" or result.get("tunedP99MissesMs") != {})):
                raise RuntimeError("Incomplete or failed capacity checks")
        if not isinstance(result, dict) or result.get("status") != "passed":
            raise RuntimeError("Incomplete exercise")
        save(directory / "result.json", result)
        evidence["result_sha256"] = digest(directory / "result.json")


def execute(profile, accepted, extended):
    import certification_drills
    import local_monitor
    sys.path.insert(0, str(ROOT / "perf"))
    import certify

    env = clean_env()
    run_id = uuid.uuid4().hex
    output = ARTIFACTS / run_id
    output.mkdir(parents=True, mode=0o700)
    print("Local evidence", output.relative_to(ROOT), flush=True)
    state = {"run": run_id, "started": utc(), "status": "incomplete", "steps": {}, "services": {},
             "configuration": "Release", "profile": "extended" if extended else "validation",
             "capacity": "pending review" if extended else "unverified", "cloud": "excluded"}
    services = Services(run_id, env, state["services"])
    try:
        with stage(state, "preflight"):
            services.check_engine()
            state["services"]["simulator_tls"] = simulator(profile)
        revision = source(env)
        state.update(revision, sdk=invoke(env, "dotnet", "--version"), python=platform.python_version(),
                     system=platform.system(), machine=platform.machine(), processors=os.cpu_count())
        components = build_and_test(env, output, state)
        with tempfile.TemporaryDirectory(prefix="r66-pack-") as tmp:
            pack = Path(tmp).resolve() / "pack"
            with stage(state, "packages") as evidence:
                audit = output / "dependency-audit.json"
                log = invoke(env, *PYTHON, ".github/scripts/smoke_packages.py", "--pack-root", pack, "--audit-report", audit)
                counts = re.search(r"Checked (\d+) packages, (\d+) components and (\d+) consumers", log)
                packages = package_manifest(pack, output / "packages")
                report = json.loads(audit.read_text(encoding="utf-8"))
                if not counts or int(counts[1]) != len(packages) or report["status"] != "passed":
                    raise RuntimeError("Package checks incomplete")
                evidence.update(packages=packages, components=int(counts[2]), consumers=int(counts[3]),
                                targets=len(report["targets"]), findings=len(report["findings"]))
            with services.running(profile, accepted) as targets:
                with stage(state, "full") as evidence:
                    coverage = test_suite(targets, output / "full", False)
                    evidence.update(coverage["assemblies"])
                    state["required_checks"] = len(coverage["checks"])
                    state["passed"] = sum(a["passed"] for a in coverage["assemblies"].values())
                    state["integration"] = local_results.integration_count(
                        output, components, coverage["assemblies"])
                    print("Release tests", state["passed"], "required checks", state["required_checks"], flush=True)
                drill_env = {**env, **{k: targets[k] for k in ("ROUTE66_RABBITMQ_CONNECTION_STRING",
                                                               "ROUTE66_POSTGRESQL_CONNECTION_STRING")}}
                drill(state, output, "recovery", lambda dest: certification_drills.run(pack, dest, drill_env))
                drill(state, output, "monitoring", lambda dest: local_monitor.run(pack, dest, env, extended=extended))
                # Do not run monitoring, the drill or integration tests concurrently with timed work.
                perf_env = {k: v for k, v in targets.items() if k not in (BUS, "ROUTE66_AZURE_TABLES_CONNECTION_STRING")}
                drill(state, output, "performance", lambda dest: certify.run(
                    dest, perf_env, extended=extended, interrupt=services.interrupt, broker_sample=services.broker_sample))
        if source(env) != revision or dependency_graph() != state["steps"]["restore-build-1"]["graph_sha256"]:
            raise RuntimeError("Candidate or harness changed")
        if extended:
            state["capacity"] = state["steps"]["performance"]["capacity"]
        state["status"] = "passed"
    finally:
        state["finished"] = utc()
        save(output / "report.json", state)
        manifest = {path.relative_to(output).as_posix(): digest(path) for path in sorted(output.rglob("*"))
                    if path.is_file() and not path.is_symlink()}
        save(output / "hashes.json", manifest)
        print("Evidence manifest SHA-256", digest(output / "hashes.json"), flush=True)
    print("Local", state["profile"], "passed. Operator sign-off and Azure certification are separate.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--accept-sql-server-eula", action="store_true", required=True)
    parser.add_argument("--dedicated-host", action="store_true", help="Run extended comparisons and sequential soaks")
    arguments = parser.parse_args()
    profile = os.environ.get(BUS, "")
    if not profile:
        parser.error("Set the local Service Bus simulator profile privately in " + BUS)
    # In-process drill helpers must not inherit cloud credentials either.
    clean = clean_env()
    os.environ.clear()
    os.environ.update(clean)
    try:
        execute(profile, arguments.accept_sql_server_eula, arguments.dedicated_host)
    except Exception as exc:
        sys.exit("Local certification incomplete (" + type(exc).__name__ + "). Inspect the last stage before retrying.")
