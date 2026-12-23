"""Run a trusted checkout's launcher with a fresh, unprivileged SDK per identity boundary."""

import os
import re
import socket
import ssl
import subprocess
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree as ET

from azure_scope import release_label, require, utc
from container_tests import Containers, check_reports
from live_identity import environment, validate_manifest
from local_services import clean_env


VERIFIER = Path(__file__).resolve().with_name("verify_azure_test_results.py")
MANAGEMENT = "Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusIdentityTests.NamespaceSetupIsIsolatedFromDelivery"
STAGES = {"management": ("bus_admin",), "full": ("bus", "tables")}


def tls_ready(host, port):
    with socket.create_connection((host, port), timeout=5) as raw:
        with ssl.create_default_context().wrap_socket(raw, server_hostname=host):
            return True


class LiveServices(Containers):
    def __init__(self, stage):
        super().__init__(False)
        self.images = {"sdk": self.images["sdk"]}

    def test(self, stage, manifest):
        targets = manifest["targets"]
        variables = {}
        grants = manifest["grants"]
        for role in STAGES[stage]:
            variables.update(environment(role, manifest["tenant"], targets, grants[role]))
        projects = ["AzureServiceBus"]
        selection = []
        if stage == "management":
            selection = ["--filter", "FullyQualifiedName=" + MANAGEMENT]
        else:
            projects.append("Sagas")
            selection = ["--filter", "FullyQualifiedName~Late4dTrain.Route66.AzureServiceBus.Tests."
                         "|FullyQualifiedName~Late4dTrain.Route66.Sagas.Tests.AzureTable"]
        # This executor has no general credential provider. Stop before expiry,
        # even if a connection pool still has an authenticated connection.
        since = datetime.now(timezone.utc).isoformat()
        for name in projects:
            project = "Late4dTrain.Route66." + name + ".Tests"
            remaining = min(grants[k]["expires"] for k in STAGES[stage]) - utc() - 90
            require(remaining > 30, "Insufficient token lifetime")
            self.dotnet("test", f"src/{project}/{project}.csproj", "--configuration", "Release", "--no-build",
                        "--logger", "trx", "--results-directory", "/results", *selection,
                        variables=variables, timeout=min(remaining, 1800))
        return since


def verify(results, since, partition="native"):
    # Resolve the verifier and assembly inventory relative to the trusted checkout.
    result = subprocess.run([sys.executable, "-B", "-E", "-s", str(VERIFIER), str(results),
                             "--integration", "--sql-server", "--live-since", since, "--partition", partition],
                            cwd=VERIFIER.parent, env=clean_env(), timeout=60,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    if result.returncode or not re.fullmatch(
            r"\d+ passed across \d+ assemblies, \d+ required checks, 0 skipped\.\n?", result.stdout):
        raise RuntimeError("Incomplete or invalid live test results")
    return result.stdout.strip()


def verify_stage(stage, results, since):
    check_reports(results)
    if stage == "full":
        return verify(results, since)
    from local_results import utc as parse_timestamp, validate
    assembly = "late4dtrain.route66.azureservicebus.tests.dll"
    report = validate(results, parse_timestamp(since), {assembly}, live=True)
    path, = results.glob("*.trx")
    method, = ET.parse(path).findall(".//{*}TestMethod")
    require(report[assembly]["passed"] == 1 and
            method.get("className") + "." + method.get("name") == MANAGEMENT, "Missing setup test")
    return "Service Bus setup verified."


def run(candidate: Path, manifest: dict, accepted: bool) -> str:
    require(accepted is True, "The live suite requires CI SQL Server licence acceptance")
    deployment = "ci-" + os.environ["GITHUB_RUN_ID"] + "-" + os.environ["GITHUB_RUN_ATTEMPT"]
    release = release_label()
    validate_manifest(manifest, deployment, release)
    summaries = []
    for stage in STAGES:
        validate_manifest(manifest, deployment, release)
        print("Running isolated", stage, "tests", flush=True)
        services = LiveServices(stage)
        with tempfile.TemporaryDirectory() as directory:
            private = Path(directory).resolve()
            results = private / "results"
            results.mkdir(mode=0o700)
            with services.running():
                services.build(private, candidate)
                if stage == "full":
                    bus = manifest["targets"]["servicebus_namespace"]
                    tables = manifest["targets"]["tables_endpoint"].removeprefix("https://")
                    for port in (443, 5671):
                        services.wait("Service Bus", lambda: tls_ready(bus, port))
                    services.wait("Azure Tables", lambda: tls_ready(tables, 443))
                since = services.test(stage, manifest)
            summaries.append(verify_stage(stage, results, since))
    return " ".join(summaries)
