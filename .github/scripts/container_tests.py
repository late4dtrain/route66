"""Run one or both PR integration suites in disposable Docker networks without Azure access."""

import argparse
import base64
import json
import os
import re
import secrets
import signal
import stat
import subprocess
import sys
import tarfile
import tempfile
import time
from contextlib import ExitStack, contextmanager
from datetime import datetime, timezone
from pathlib import Path

from local_services import Services, clean_env
from summarize_tests import summary

ROOT = Path(__file__).resolve().parents[2]
SDK = "mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e"
SQL = "mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff"
AZURE_SQL = "mcr.microsoft.com/mssql/azure-sql-db-server:latest@sha256:a3591ad6a6b0e47e768de141cd211c0bef2bf0b739cec0ff21b777894d6b411a"
FULL = {
    "sdk": SDK, "bus": SDK, "sql": SQL,
    "rabbit": "rabbitmq:4.4-alpine@sha256:43337eefeadfb4e41a3ca19fc469f0bc93db4c318438767eea89c427c1bea657",
    "postgres": "postgres:17@sha256:67f41722b7a8cbdb868a44a4995c846eddfdc2973bccb291ce937dce88ad5675",
    "mongo": "mongo:7@sha256:2e7d41a1f44c2298ee549ab9be485f1e09fc80864b39d55b2a738d7bd8651208",
    "tables": "mcr.microsoft.com/azure-storage/azurite:3.37.0@sha256:830430c1da1a2d537e08f3e6764dd1f5ae00cf0346bcaf625b968ec3f0971fd5",
}


def snapshot(archive, source=ROOT, extra=()):
    # Include local edits but never the Git directory, operator evidence, caches or CI control files.
    paths = subprocess.check_output(
        ["git", "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--",
         "src", "demo", "perf", "README.md", "LICENSE", "global.json", "NuGet.Config", *extra],
        cwd=source, env=clean_env()).decode().split("\0")
    with tarfile.open(archive, "w") as tar:
        for name in filter(None, paths):
            path = source / name
            if not path.is_relative_to(source) or not path.is_file() or path.resolve() != path:
                raise ValueError("Expected ordinary source files")
            tar.add(path, arcname=name, recursive=False)


class Cancelled(Exception):
    """Do not let readiness retries treat cancellation as a transient I/O error."""


class Containers(Services):
    def __init__(self, azure_sql):
        super().__init__("pr-" + secrets.token_hex(16), clean_env(), {})
        self.images = {"sdk": SDK, "sql": AZURE_SQL} if azure_sql else FULL.copy()

    @staticmethod
    def service_host(service):
        return service

    def pull(self):
        for image in dict.fromkeys(self.images.values()):
            print("Image", image, flush=True)
            try:
                self.docker("image", "inspect", "--format", "{{.Id}}", image)
            except RuntimeError:
                self.docker("pull", image, timeout=360)

    def start_container(self, name, variables, options=(), command=()):
        # Show only the launcher's service name. Docker arguments may contain test settings.
        print("Starting", name, "container", flush=True)
        keys = [item for key in variables for item in ("--env", key)]
        if "--log-driver" not in options:
            options = (*options, "--log-driver", "local", "--log-opt", "max-size=1m", "--log-opt", "max-file=2")
        cid = self.docker("create", "--network", self.prefix, "--network-alias", name,
                          "--label", self.label, *options, *keys, self.images[name], *command,
                          variables=variables)
        if not re.fullmatch("[a-f0-9]{64}", cid):
            raise RuntimeError("Invalid container ID")
        self.created[name] = cid
        self.docker("start", cid)
        return cid

    def start(self, service, port, variables=None, command=()):
        self.start_container(service, variables or {}, command=command)
        return port

    @staticmethod
    def wait(service, probe):
        print("Checking", service, flush=True)
        Services.wait(service, probe)

    def rabbit_ready(self, port):
        return "Server startup complete" in self.docker("logs", "--tail", "200", self.created["rabbit"])

    def remove_network(self):
        def networks():
            return self.docker("network", "ls", "-q", "--no-trunc", "--filter", "label=" + self.label).splitlines()

        for network in networks():
            if not re.fullmatch("[a-f0-9]{64}", network):
                raise RuntimeError("Invalid network ID")
            self.docker("network", "rm", network)
        if networks():
            raise RuntimeError("Network cleanup incomplete")

    @contextmanager
    def running(self):
        self.check_engine()
        self.pull()
        cleaning = False
        cancelled = False

        def cancel(*_):
            nonlocal cancelled
            cancelled = True
            if not cleaning:
                raise Cancelled("Container tests cancelled")

        with ExitStack() as cleanup:
            for sig in (signal.SIGINT, signal.SIGTERM):
                cleanup.callback(signal.signal, sig, signal.signal(sig, cancel))
            cleanup.callback(self.remove_network)
            cleanup.callback(self.cleanup)
            try:
                self.docker("network", "create", "--label", self.label, self.prefix)
                yield
            finally:
                cleaning = True
        if cancelled:
            raise Cancelled("Container tests cancelled during cleanup")

    def build(self, private, source=ROOT, *, extra=()):
        # Build before starting the databases. No service credentials or host Docker socket at build time.
        archive = private / "source.tar"
        snapshot(archive, source, extra)
        user = f"{os.getuid()}:{os.getgid()}" if os.name == "posix" else "1000:1000"
        options = ("--init", "--user", user, "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                   "--mount", f"type=bind,source={archive},target=/source.tar,readonly",
                   "--mount", f"type=bind,source={private / 'results'},target=/results", "--workdir", "/tmp")
        self.start_container("sdk", {"HOME": "/tmp", "DOTNET_NOLOGO": "true", "DOTNET_PROCESSOR_COUNT": "2",
                                     "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}, options, ("sleep", "infinity"))
        self.execute("sdk", "sh", "-ec", "test ! -e /var/run/docker.sock && test ! -e /run/docker.sock "
                     "&& test -z \"$DOCKER_HOST\" && test \"$(id -u)\" != 0")
        self.execute("sdk", "tar", "-xf", "/source.tar")
        print("Building Release", flush=True)
        self.dotnet("build", "src/Route66.slnx", "--configuration", "Release", "-m:2", "--disable-build-servers")

    def dotnet(self, *args, variables=None, timeout=1800):
        keys = [item for key in variables or {} for item in ("--env", key)]
        # Untrusted builds can write arbitrary amounts of non-text output.
        self.docker("exec", *keys, self.created["sdk"], "dotnet", *args,
                    variables=variables, timeout=timeout, capture=False)

    def azure_sql(self):
        password = secrets.token_hex(20) + "aZ9"
        self.start("sql", 1433, {"ACCEPT_EULA": "Y", "MSSQL_SA_PASSWORD": password})

        def query(statement, database="master"):
            return self.execute("sql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-b", "-l", "5", "-t", "15",
                                "-S", "localhost", "-U", "sa", "-d", database, "-Q", statement,
                                variables={"SQLCMDPASSWORD": password})

        self.wait("Azure SQL container", lambda: query("SELECT 1"))
        query("CREATE DATABASE route66_tests")
        # Connect directly to the new database. Azure SQL does not allow USE to switch databases.
        self.wait("Azure SQL Database engine 5", lambda: query(
            "IF DB_NAME() <> 'route66_tests' OR ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), 0) <> 5 "
            "OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), '') <> 'SQL Azure' "
            "THROW 50000, 'Unexpected SQL engine', 1", "route66_tests"))
        return {"SQLSERVER": f"Server=sql,1433;Database=route66_tests;User ID=sa;Password={password};"
                             "Encrypt=true;TrustServerCertificate=true"}

    def full(self):
        import container_bus

        profile = container_bus.start(self, SDK)
        account = base64.b64encode(secrets.token_bytes(64)).decode()
        self.start("tables", 10002, {"AZURITE_ACCOUNTS": "route66:" + account},
                   ("azurite-table", "--tableHost", "0.0.0.0", "--disableProductStyleUrl", "--loose"))
        targets = self.provision_data_services()
        self.wait("SQL Server test database", lambda: self.execute(
            "sql", "sh", "-ec", 'export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"; exec /opt/mssql-tools18/bin/sqlcmd "$@"',
            "sqlcmd", "-C", "-b", "-l", "5", "-U", "sa", "-S", "localhost", "-d", "route66_tests", "-Q",
            "IF ISNULL(CONVERT(int, SERVERPROPERTY('EngineEdition')), 0) <> 3 "
            "THROW 50000, 'Unexpected SQL Server edition', 1"))
        self.wait("Azurite Tables", lambda: self.execute(
            "sdk", "sh", "-ec", "curl -sS --max-time 4 -D - -o /dev/null http://tables:10002/route66/Tables "
            "| grep -qi '^Server: Azurite'"))
        targets["AZURE_TABLES"] = (f"DefaultEndpointsProtocol=http;AccountName=route66;AccountKey={account};"
                                   "TableEndpoint=http://tables:10002/route66")
        targets["SERVICEBUS"] = profile
        ca = container_bus.ca(self)
        self.execute("sdk", "sh", "-ec",
                     'cat /etc/ssl/certs/ca-certificates.crt > /tmp/trust.crt; printf "%s\\n" "$BUS_CA" >> /tmp/trust.crt',
                     variables={"BUS_CA": ca})
        return targets

    def test(self, targets, azure_sql):
        variables = {"ROUTE66_" + key + "_CONNECTION_STRING": value for key, value in targets.items()}
        selection = []
        if azure_sql:
            import container_sql
            selection = ["--filter", container_sql.FILTER]
        else:
            variables["SSL_CERT_FILE"] = "/tmp/trust.crt"
            # Exercise a publish/receive, a transaction and a Tables round trip
            # through the actual providers. Keep these probes out of the TRX set.
            probes = {
                "RabbitMq": "RabbitMqBrokerTests.PublishAsync_WhenAQueueIsBoundToTheExchange_DeliversTheEventToIt",
                "Inbox": "MongoDbInboxTests.LocalRetry_EnlistsTheNewAttemptAndCommitsOnlyItsWrite",
                "Sagas": "AzureTableSagaStateStoreTests.ReadPageAsync_PreservesExclusiveProgressAndScope",
            }
            print("Checking publish, transaction and table operations", flush=True)
            assemblies = [f"Late4dTrain.Route66.{name}.Tests" for name in probes]
            self.dotnet("vstest", *(f"src/{a}/bin/Release/net10.0/{a}.dll" for a in assemblies),
                        "--TestCaseFilter:" + "|".join("FullyQualifiedName~" + test for test in probes.values()),
                        "--ResultsDirectory:/tmp/probes", "--Logger:trx", variables=variables, timeout=150)
            self.execute("sdk", "sh", "-ec",
                         """test "$(grep -h '<UnitTestResult .*outcome=\"Passed\"' /tmp/probes/*.trx | wc -l)" -eq 3""")
        print("Running Release tests", flush=True)
        since = datetime.now(timezone.utc).isoformat()
        self.dotnet("test", "src/Route66.slnx", "--configuration", "Release", "--no-build", "-m:2", "--logger", "trx",
                    "--results-directory", "/results", *selection, variables=variables)
        return since


def check_reports(results):
    # The SDK container has stopped. Check the entire private bind mount
    # before allowing either verifier or the summary to open candidate files.
    budget = 32 * 1024 * 1024
    for path in results.iterdir():
        info = path.lstat()
        budget -= info.st_size
        if (path.suffix != ".trx" or not stat.S_ISREG(info.st_mode) or info.st_nlink != 1
                or not 0 < info.st_size <= 8 * 1024 * 1024 or budget < 0):
            raise ValueError("Invalid test result file")
        data = path.read_bytes()
        if b"\x00" in data or b"<!DOCTYPE" in data:
            raise ValueError("Invalid TRX XML")
        data.decode("utf-8")


def verify(results, since, azure_sql):
    import container_sql

    if azure_sql:
        return container_sql.verify(results, since)
    evidence = results.parent / "coverage.json"
    subprocess.run([sys.executable, "-B", str(ROOT / ".github/scripts/verify_azure_test_results.py"), str(results),
                    "--integration", "--sql-server", "--local-since", since, "--evidence", str(evidence)],
                   env=clean_env(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=60)
    container_sql.verify(results, since, full=True)
    return sum(row["passed"] for row in json.loads(evidence.read_text(encoding="utf-8"))["assemblies"].values())


def run(azure_sql, accepted, source=ROOT):
    if accepted is not True:
        raise ValueError("SQL container licence acceptance required")
    services = Containers(azure_sql)
    with tempfile.TemporaryDirectory() as directory:
        private = Path(directory).resolve()
        results = private / "results"
        results.mkdir(mode=0o700)
        with services.running():
            services.build(private, source)
            targets = services.azure_sql() if azure_sql else services.full()
            since = services.test(targets, azure_sql)
        print("Verifying fresh results after cleanup", flush=True)
        check_reports(results)
        passed = verify(results, since, azure_sql)
        if passed <= 0:
            raise ValueError("No passing test cases")
        print("\n" + summary(results) + "\n", flush=True)
        return passed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("suite", choices=("full", "azure-sql", "both"))
    parser.add_argument("--candidate", type=Path, default=ROOT, help="Separate checkout to build inside Docker")
    parser.add_argument("--accept-sql-server-eula", action="store_true")
    parser.add_argument("--accept-azure-sql-eula", action="store_true")
    args = parser.parse_args()
    suites = {"full": args.accept_sql_server_eula, "azure-sql": args.accept_azure_sql_eula}
    selected = list(suites) if args.suite == "both" else [args.suite]
    if not all(suites[name] for name in selected):
        parser.error("Explicit licence acceptance is required for each selected SQL image")
    started = time.monotonic()
    try:
        count = 0
        for name in selected:
            print(f"Starting {name}", flush=True)
            count += run(name == "azure-sql", suites[name], args.candidate.resolve())
    except Exception:
        # Docker error text, process arguments, raw tool output and TRX may contain private values.
        sys.exit("Container checks failed. Review the last completed step and reproduce locally.")
    print(f"{args.suite}: {count} passed, cleanup confirmed in {time.monotonic() - started:.0f}s.")


if __name__ == "__main__":
    main()
