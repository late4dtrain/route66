"""Run an admitted merge candidate on an unprivileged, disposable Docker runner."""

import os
import re
import secrets
import shutil
import signal
import socket
import ssl
import subprocess
import sys
import tempfile
from contextlib import ExitStack, contextmanager
from datetime import datetime, timezone
from pathlib import Path

from local_services import Services, clean_env


# Reviewed Linux images for the live lane. Update alongside the local certification matrix.
IMAGES = {
    "rabbit": "rabbitmq:4.4-alpine@sha256:43337eefeadfb4e41a3ca19fc469f0bc93db4c318438767eea89c427c1bea657",
    "mongo": "mongo:7@sha256:2e7d41a1f44c2298ee549ab9be485f1e09fc80864b39d55b2a738d7bd8651208",
    "postgres": "postgres:17@sha256:67f41722b7a8cbdb868a44a4995c846eddfdc2973bccb291ce937dce88ad5675",
    "sql": "mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff",
    "sdk": "mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e",
}
VERIFIER = Path(__file__).resolve().with_name("verify_azure_test_results.py")


class Cancelled(Exception):
    """Distinct from the transient connection and Docker errors retried by readiness probes."""


def live_targets(credentials, namespace, account):
    """Match the two AzureRM outputs against independently derived resource names."""
    if (not re.fullmatch(r"route66-tests-[0-9a-f]{20}", namespace)
            or account != "r66t" + namespace.removeprefix("route66-tests-")
            or set(credentials) != {"servicebus_connection_string", "storage_connection_string"}):
        raise ValueError("Unexpected Azure deployment or credentials")
    bus = credentials["servicebus_connection_string"]
    tables = credentials["storage_connection_string"]
    key = r"[A-Za-z0-9+/]{32,128}={0,2}"
    if (not isinstance(bus, str) or not isinstance(tables, str)
            or not re.fullmatch(rf"Endpoint=sb://{namespace}\.servicebus\.windows\.net/;SharedAccessKeyName=route66-tests;"
                                rf"SharedAccessKey={key};?", bus)
            or not re.fullmatch(rf"DefaultEndpointsProtocol=https;AccountName={account};AccountKey={key};"
                                r"EndpointSuffix=core\.windows\.net;?", tables)):
        raise ValueError("Azure endpoints do not match the temporary deployment")
    return {"SERVICEBUS": bus, "AZURE_TABLES": tables}


def tls_ready(host, port):
    with socket.create_connection((host, port), timeout=5) as raw:
        with ssl.create_default_context().wrap_socket(raw, server_hostname=host):
            return True


class LiveServices(Services):
    """Use service DNS aliases inside one bridge. No ports are published to the host."""

    def __init__(self):
        super().__init__("live-" + secrets.token_hex(16), clean_env(), {})

    @staticmethod
    def service_host(service):
        return service

    def start_container(self, name, variables, options=(), command=()):
        # Supply names, never credential values, on the Docker command line.
        env = [part for key in variables for part in ("--env", key)]
        cid = self.docker("create", "--network", self.prefix, "--network-alias", name,
                          "--label", self.label, *options, *env, IMAGES[name], *command,
                          variables=variables, timeout=240)
        if not re.fullmatch("[a-f0-9]{64}", cid):
            raise RuntimeError("Invalid Docker container ID")
        self.created[name] = cid
        self.docker("start", cid)
        return cid

    def start(self, service, port, variables=None, command=()):
        self.start_container(service, variables or {}, ("--log-driver", "local", "--log-opt", "max-size=1m",
                                                        "--log-opt", "max-file=2"), command)
        return port

    def rabbit_ready(self, port):
        # Starting the Erlang tools before the broker can break cookie ownership.
        return "Server startup complete" in self.docker("logs", "--tail", "200", self.created["rabbit"])

    def remove_network(self):
        # A cancellation can arrive before 'create' returns the ID.
        networks = self.docker("network", "ls", "-q", "--no-trunc", "--filter", "label=" + self.label)
        for network in networks.splitlines():
            if not re.fullmatch("[a-f0-9]{64}", network):
                raise RuntimeError("Invalid Docker network ID")
            self.docker("network", "rm", network)

    @contextmanager
    def network(self):
        self.check_engine()
        cleaning = False

        def cancel(*_):
            if not cleaning:
                raise Cancelled("Live run superseded")

        with ExitStack() as cleanup:
            previous = signal.signal(signal.SIGTERM, cancel)
            cleanup.callback(signal.signal, signal.SIGTERM, previous)
            cleanup.callback(self.remove_network)
            cleanup.callback(self.cleanup)
            try:
                network_id = self.docker("network", "create", "--label", self.label, self.prefix)
                if not re.fullmatch("[a-f0-9]{64}", network_id):
                    raise RuntimeError("Invalid Docker network ID")
                yield
            finally:
                cleaning = True

    def test(self, source, results, targets):
        user = f"{os.getuid()}:{os.getgid()}" if os.name == "posix" else "1000:1000"
        if user.startswith("0:"):
            raise ValueError("A non-root runner is required")
        variables = {"ROUTE66_" + key + "_CONNECTION_STRING": value for key, value in targets.items()}
        variables.update(HOME="/tmp", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="true")
        options = ("--init", "--user", user, "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                   "--pids-limit", "768", "--memory", "3g", "--log-driver", "none",
                   "--mount", f"type=bind,source={source},target=/source",
                   "--mount", f"type=bind,source={results},target=/results", "--workdir", "/source")
        command = ("dotnet", "test", "src/Route66.slnx", "--configuration", "Release",
                   "--logger", "trx", "--results-directory", "/results")
        since = datetime.now(timezone.utc).isoformat()
        cid = self.start_container("sdk", variables, options, command)
        # Never attach to candidate output. Only read files after every process has stopped.
        if self.docker("wait", cid, timeout=30 * 60) != "0":
            raise RuntimeError("Candidate build or tests failed")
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


def run(candidate: Path, credentials: dict, namespace: str, account: str, accepted: bool) -> str:
    """Return only a verified aggregate. Credentials must come from the trusted handoff."""
    if accepted is not True:
        raise ValueError("The live suite requires CI SQL Server licence acceptance")
    targets = live_targets(credentials, namespace, account)
    services = LiveServices()
    with tempfile.TemporaryDirectory() as private:
        source, results = Path(private) / "source", Path(private) / "results"
        # Never mount the checkout, Git metadata, runner controls, caches or Docker socket.
        # Preserve symlinks as links so host-side copying cannot follow them outside the tree.
        shutil.copytree(candidate, source, symlinks=True, ignore=shutil.ignore_patterns(".git"))
        results.mkdir(mode=0o700)
        with services.network():
            targets.update(services.provision_data_services())
            for port in (443, 5671):
                services.wait("Service Bus", lambda: tls_ready(namespace + ".servicebus.windows.net", port))
            services.wait("Azure Tables", lambda: tls_ready(account + ".table.core.windows.net", 443))
            since = services.test(source, results, targets)
        return verify(results, since)
