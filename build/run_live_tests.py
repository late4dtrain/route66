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

import container_sql
from azure_access import SQL_PROBE, check_egress
from azure_scope import capture, release_label, require, utc
from container_tests import Containers, check_reports
from live_identity import environment, validate_manifest
from local_services import clean_env


VERIFIER = Path(__file__).resolve().with_name("verify_azure_test_results.py")
MANAGEMENT = "Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusIdentityTests.NamespaceSetupIsIsolatedFromDelivery"
STAGES = {"management": ("bus_admin",), "full": ("bus", "tables"), "azure-sql": ("sql_schema",)}


def tls_ready(host, port):
    with socket.create_connection((host, port), timeout=5) as raw:
        with ssl.create_default_context().wrap_socket(raw, server_hostname=host):
            return True


def probe_sql(manifest):
    # The handoff checked this VM's HTTPS egress. Use the trusted binary to verify the
    # actual SQL route and contained user before any code from the candidate can run.
    grant = manifest["grants"]["sql_schema"]
    env = clean_env() | environment("sql_schema", manifest["tenant"], manifest["targets"], grant)
    env["ROUTE66_LIVE_SQL_EXPECTED_IPV4"] = os.environ["AZURE_SQL_TEST_IPV4"]
    remaining = grant["expires"] - utc() - 90
    require(remaining > 30, "Insufficient SQL probe lifetime")
    capture("dotnet", str(SQL_PROBE), "schema", cwd=SQL_PROBE.parent, env=env, timeout=min(195, remaining))


class LiveServices(Containers):
    def __init__(self, stage):
        super().__init__(False)
        self.images = {k: v for k, v in self.images.items()
                       if k == "sdk" or stage == "full" and k in ("rabbit", "mongo", "postgres", "sql")}

    def test(self, stage, manifest, local):
        targets = manifest["targets"]
        variables = {"ROUTE66_" + key + "_CONNECTION_STRING": value for key, value in local.items()}
        grants = manifest["grants"]
        for role in STAGES[stage]:
            variables.update(environment(role, manifest["tenant"], targets, grants[role]))
        project = "src/Route66.slnx"
        selection = []
        if stage == "management":
            project = "src/Late4dTrain.Route66.AzureServiceBus.Tests/Late4dTrain.Route66.AzureServiceBus.Tests.csproj"
            selection = ["--filter", "FullyQualifiedName=" + MANAGEMENT]
        elif stage == "azure-sql":
            selection = ["--filter", container_sql.FILTER]
        # This executor has no general credential provider. Stop before expiry,
        # even if a connection pool still has an authenticated connection.
        remaining = min(grants[k]["expires"] for k in STAGES[stage]) - utc() - 90
        require(remaining > 30, "Insufficient token lifetime")
        since = datetime.now(timezone.utc).isoformat()
        self.dotnet("test", project, "--configuration", "Release", "--no-build", "-m:2",
                    "--logger", "trx", "--results-directory", "/results", *selection,
                    variables=variables, timeout=min(remaining, 1800))
        return since


def verify(results, since):
    # Resolve the verifier and assembly inventory relative to the trusted checkout.
    result = subprocess.run([sys.executable, "-B", "-E", "-s", str(VERIFIER), str(results),
                             "--integration", "--sql-server", "--live-since", since],
                            cwd=VERIFIER.parent, env=clean_env(), timeout=60,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    if result.returncode or not re.fullmatch(
            r"\d+ passed across \d+ assemblies, \d+ required checks, 0 skipped\.\n?", result.stdout):
        raise RuntimeError("Incomplete or invalid live test results")
    return result.stdout.strip()


def verify_stage(stage, results, since):
    check_reports(results)
    if stage == "full":
        summary = verify(results, since)
        container_sql.verify(results, since, full=True)
        return summary
    if stage == "azure-sql":
        count = container_sql.verify(results, since)
        return f"Azure SQL verified {count} cases."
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
    probe_sql(manifest)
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
                local = {}
                if stage == "full":
                    local = services.provision_data_services()
                    bus = manifest["targets"]["servicebus_namespace"]
                    tables = manifest["targets"]["tables_endpoint"].removeprefix("https://")
                    for port in (443, 5671):
                        services.wait("Service Bus", lambda: tls_ready(bus, port))
                    services.wait("Azure Tables", lambda: tls_ready(tables, 443))
                elif stage == "azure-sql":
                    # Earlier stages and the isolated build can take long enough for egress to drift.
                    check_egress("AZURE_SQL_TEST_IPV4")
                since = services.test(stage, manifest, local)
            summaries.append(verify_stage(stage, results, since))
    return " ".join(summaries)
