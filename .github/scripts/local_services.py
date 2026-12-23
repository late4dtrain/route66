"""Disposable, loopback-only dependencies for the Route66 local certification run."""

import base64
import http.client
import ipaddress
import json
import os
import re
import secrets
import socket
import ssl
import subprocess
import time
from contextlib import contextmanager

IMAGES = {
    "rabbit": "rabbitmq:4.4-alpine",
    "sql": "mcr.microsoft.com/mssql/server:2022-latest",
    "postgres": "postgres:17",
    "mongo": "mongo:7",
    "tables": "mcr.microsoft.com/azure-storage/azurite:3.37.0",
}
BUS = "ROUTE66_SERVICEBUS_CONNECTION_STRING"


def clean_env():
    # Only pass the local toolchain, platform and trust settings. In particular, do
    # not forward an ambient provider, cloud identity, proxy or test target.
    allowed = {
        "PATH", "PATHEXT", "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "WINDIR",
        "SYSTEMROOT", "SYSTEMDRIVE", "COMSPEC", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
        "USER", "USERNAME", "USERDOMAIN", "TEMP", "TMP", "TMPDIR", "APPDATA", "LOCALAPPDATA",
        "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432", "ALLUSERSPROFILE",
        "LANG", "LC_ALL", "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "XDG_RUNTIME_DIR",
        "SSL_CERT_FILE", "SSL_CERT_DIR",
    }
    result = {k: v for k, v in os.environ.items() if k.upper() in allowed}
    result.update(DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="true", DOTNET_CLI_UI_LANGUAGE="en-US",
                  DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", GIT_TERMINAL_PROMPT="0", PYTHONDONTWRITEBYTECODE="1")
    return result


def simulator(profile):
    # A connection string can override its first endpoint with a later setting.
    if not re.fullmatch(r"Endpoint=sb://localhost/?;SharedAccessKeyName=[^;\s]+;SharedAccessKey=[^;\s]+;?", profile):
        raise ValueError("Supply a three-field localhost simulator profile only")
    hosts = socket.getaddrinfo("localhost", None, type=socket.SOCK_STREAM)
    if not hosts or any(not ipaddress.ip_address(h[4][0]).is_loopback for h in hosts):
        raise ValueError("localhost resolves outside the loopback interface")
    context = ssl.create_default_context()
    observed = {}
    for port in (443, 5671):
        with socket.create_connection(("localhost", port), timeout=5) as raw:
            with context.wrap_socket(raw, server_hostname="localhost") as channel:
                observed[str(port)] = channel.version()
    return observed


class Services:
    def __init__(self, run_id, env, report):
        self.env = env
        self.report = report
        self.prefix = "r66-" + run_id
        self.label = "route66.certification=" + run_id
        self.created = {}
        self.context = None

    def docker(self, *args, variables=None, timeout=60, capture=True):
        prefix = ["docker", "--context", self.context] if self.context else ["docker"]
        result = subprocess.run([*prefix, *args], env={**self.env, **(variables or {})},
                                stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL, timeout=timeout)
        if result.returncode:
            raise RuntimeError("Docker operation failed: " + args[0])
        return result.stdout.decode("utf-8").strip() if capture else ""

    def check_engine(self):
        self.context = self.docker("context", "show")
        host = self.docker("context", "inspect", self.context, "--format", "{{.Endpoints.docker.Host}}")
        if not (host.startswith("unix:///") or host.startswith("npipe:////./pipe/")):
            raise ValueError("A local Docker socket is required")
        self.env["DOCKER_CONTEXT"] = self.context
        self.report["engine"] = self.docker("version", "--format", "{{.Server.Version}}")
        self.report["cpu_count"] = int(self.docker("info", "--format", "{{.NCPU}}"))
        self.report["memory_bytes"] = int(self.docker("info", "--format", "{{.MemTotal}}"))

    def start(self, service, port, variables=None, command=()):
        image = IMAGES[service]
        image_id = self.docker("image", "inspect", "--format", "{{.Id}}", image)
        self.report.setdefault("images", {})[service] = {"name": image, "id": image_id}
        options = ["--name", self.prefix + "-" + service, "--label", self.label,
                   "--publish", "127.0.0.1::" + str(port)]
        for key in variables or {}:
            options.extend(["--env", key])
        cid = self.docker("create", *options, image_id, *command, variables=variables)
        if not re.fullmatch("[a-f0-9]{64}", cid):
            raise RuntimeError("Invalid Docker container ID")
        self.created[service] = cid
        self.docker("start", cid)
        binding = self.docker("port", cid, str(port) + "/tcp")
        if not re.fullmatch(r"127\.0\.0\.1:\d+", binding):
            raise RuntimeError("Port not bound exclusively to IPv4 loopback")
        return int(binding.split(":")[1])

    def execute(self, service, *args, variables=None):
        options = [part for key in variables or {} for part in ("--env", key)]
        self.docker("exec", *options, self.created[service], *args, variables=variables, timeout=25)
        return True

    @staticmethod
    def wait(service, probe):
        deadline = time.monotonic() + 120
        while time.monotonic() < deadline:
            try:
                if probe():
                    print("Ready", service, flush=True)
                    return
            except (RuntimeError, OSError, subprocess.TimeoutExpired, http.client.HTTPException):
                pass
            time.sleep(1)
        raise RuntimeError("Service did not become ready: " + service)

    def broker_sample(self):
        raw = self.docker("exec", self.created["rabbit"], "rabbitmqctl", "-q", "list_connections",
                          "--formatter", "json", "channels", timeout=20)
        rows = json.loads(raw)
        return {"connections": len(rows), "channels": sum(row["channels"] for row in rows)}

    def rabbit_ready(self, port):
        # Running Erlang CLI tools as root before the node starts can leave
        # a root-owned cookie in the fresh volume. Wait for AMQP first.
        with socket.create_connection(("127.0.0.1", port), timeout=3) as client:
            client.sendall(b"AMQP\x00\x00\x09\x01")
            if client.recv(1) != b"\x01":
                return False
        return self.execute("rabbit", "rabbitmq-diagnostics", "-q", "check_port_connectivity")

    def interrupt(self):
        cid = self.created["rabbit"]
        self.docker("pause", cid)
        try:
            start = time.monotonic()
            time.sleep(3)
            return (time.monotonic() - start) * 1000
        finally:
            self.docker("unpause", cid)

    def cleanup(self):
        # Reconcile by a random run label as well as IDs, including a create
        # interrupted before the Docker client returned the ID.
        removed = 0
        for cid in self.docker("ps", "-aq", "--no-trunc", "--filter", "label=" + self.label).splitlines():
            if re.fullmatch("[a-f0-9]{64}", cid):
                try:
                    self.docker("rm", "--force", "--volumes", cid)
                    removed += 1
                except (OSError, RuntimeError, subprocess.TimeoutExpired):
                    continue
        left = self.docker("ps", "-aq", "--filter", "label=" + self.label)
        self.report["cleanup"] = {"removed": removed, "remaining": len(left.splitlines())}
        if left:
            raise RuntimeError("Container cleanup incomplete for this run")

    @staticmethod
    def service_host(service):
        return "127.0.0.1"

    def provision_data_services(self):
        """Start the same broker and transactional stores for local and live runs."""
        password = secrets.token_hex(20) + "aZ9"
        user = "route66"
        sql = self.start("sql", 1433, {"ACCEPT_EULA": "Y", "MSSQL_SA_PASSWORD": password})
        rabbit = self.start("rabbit", 5672, {"RABBITMQ_DEFAULT_USER": user, "RABBITMQ_DEFAULT_PASS": password})
        postgres = self.start("postgres", 5432, {"POSTGRES_USER": user, "POSTGRES_PASSWORD": password,
                                               "POSTGRES_DB": user})
        mongo = self.start("mongo", 27017, command=("--replSet", "route66", "--bind_ip_all"))

        def sql_query(statement):
            return self.execute("sql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa",
                                "-l", "3", "-b", "-Q", statement, variables={"SQLCMDPASSWORD": password})

        self.wait("MongoDB", lambda: self.execute("mongo", "mongosh", "--quiet", "--eval", "db.adminCommand({ping:1})"))
        self.execute("mongo", "mongosh", "--quiet", "--eval",
                     'rs.initiate({_id:"route66",members:[{_id:0,host:"localhost:27017"}]})')
        self.wait("MongoDB primary", lambda: self.execute("mongo", "mongosh", "--quiet", "--eval",
                                                        "quit(db.hello().isWritablePrimary ? 0 : 1)"))
        self.wait("PostgreSQL", lambda: self.execute("postgres", "pg_isready", "-h", "127.0.0.1", "-U", user, "-d", user))
        self.wait("SQL Server", lambda: sql_query("SELECT 1"))
        sql_query("CREATE DATABASE route66_tests")
        self.wait("RabbitMQ", lambda: self.rabbit_ready(rabbit))
        mongo_uri = f"mongodb://{self.service_host('mongo')}:{mongo}/?directConnection=true&replicaSet=route66"
        return {
            "RABBITMQ": f"amqp://{user}:{password}@{self.service_host('rabbit')}:{rabbit}/",
            "POSTGRESQL": f"Host={self.service_host('postgres')};Port={postgres};Username={user};Password={password};Database={user}",
            "SQLSERVER": f"Server={self.service_host('sql')},{sql};User ID=sa;Password={password};Database=route66_tests;Encrypt=false",
            "MONGODB": mongo_uri, "INBOX_MONGODB": mongo_uri, "OUTBOX_MONGODB": mongo_uri,
        }

    def provision(self, profile):
        targets = self.provision_data_services()
        user = "route66"
        account_key = base64.b64encode(secrets.token_bytes(64)).decode()
        tables = self.start("tables", 10002, {"AZURITE_ACCOUNTS": user + ":" + account_key},
                            ("azurite-table", "--tableHost", "0.0.0.0", "--loose"))

        def table_up():
            client = http.client.HTTPConnection("127.0.0.1", tables, timeout=3)
            try:
                client.request("GET", "/" + user + "/Tables")
                response = client.getresponse()
                return response.status in (400, 403) and "Azurite" in response.getheader("Server", "")
            finally:
                client.close()

        self.wait("Azurite Tables", table_up)
        targets["AZURE_TABLES"] = (f"DefaultEndpointsProtocol=http;AccountName={user};AccountKey={account_key};"
                                   f"TableEndpoint=http://127.0.0.1:{tables}/{user}")
        targets["SERVICEBUS"] = profile
        return {**self.env, **{"ROUTE66_" + k + "_CONNECTION_STRING": v for k, v in targets.items()}}

    @contextmanager
    def running(self, profile, accepted):
        if not accepted:
            raise ValueError("Local SQL Server licence acceptance required")
        self.check_engine()
        self.report["simulator_tls"] = simulator(profile)
        try:
            yield self.provision(profile)
        finally:
            self.cleanup()
