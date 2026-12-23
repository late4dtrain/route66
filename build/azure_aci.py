"""Run the isolated provider partition. No credential-bearing request passes through Terraform."""

import hashlib
import http.client
import json
import os
import secrets
import time
import zipfile
from datetime import datetime, timezone
from urllib.parse import parse_qs, quote, urlsplit

import container_sql
from azure_plan import ACI_API, tags
from azure_scope import ARM, capture, require, timestamp, utc
from container_tests import Containers, FULL, check_reports
from run_live_tests import verify

CONTAINER = "route66-aci"
LIMIT = 32 * 1024 * 1024
# Shared loopback, no published ports, persistent storage or managed identity.
SIZES = {"sql": (2, 4), "mongo": (1, 2), "postgres": (1, 1.5), "rabbit": (1, 1.5), "sdk": (2, 4)}
# Keep these in sync with the launcher. Never echo Azure messages, command output or signed URLs.
FAILURES = {
    50: "bundle download", 51: "bundle integrity", 52: "bundle extraction",
    10: "launcher configuration", 11: "service readiness", 12: "test discovery",
    20: "Core", 21: "Inbox", 22: "Operations", 23: "Outbox.EntityFrameworkCore", 24: "Outbox",
    25: "Perf", 26: "Recovery", 27: "Sagas", 28: "Direct", 29: "RabbitMq", 30: "other test project",
    40: "evidence packaging", 41: "evidence transport", 42: "upload forbidden",
    43: "upload conflict", 44: "upload rejected", 137: "process killed", 143: "process terminated",
}
START = """set -eu
mkdir /tmp/suite
cd /tmp/suite
curl --fail --silent --max-time 240 "$BUNDLE_URL" -o suite.tar.gz || exit 50
unset BUNDLE_URL
echo "$BUNDLE_HASH  suite.tar.gz" | sha256sum -c - >/dev/null || exit 51
tar -xzf suite.tar.gz || exit 52
exec dotnet runner/AciRunner.dll"""


def build_bundle(directory):
    services = Containers(False)
    services.images = {"sdk": FULL["sdk"]}
    results = directory / "results"
    results.mkdir(mode=0o700)
    with services.running():
        services.build(directory, extra=("build/aci-runner",))
        services.dotnet("publish", "build/aci-runner/AciRunner.csproj", "-c", "Release", "-o", "runner")
        services.docker("exec", services.created["sdk"], "sh", "-ec",
                        "tar -czf /results/suite.tar.gz README.md runner src/Route66.slnx "
                        "src/*.Tests/bin/Release/net10.0 perf/*.Tests/bin/Release/net10.0", timeout=240)
    bundle, = results.iterdir()
    require(bundle.name == "suite.tar.gz" and not bundle.is_symlink() and bundle.is_file()
            and bundle.stat().st_nlink == 1 and 0 < bundle.stat().st_size < 1024**3, "Invalid test bundle")
    return bundle


def specification(record, download, upload, digest, binding):
    password = secrets.token_hex(20) + "aZ9"
    variables = {
        "sql": {"ACCEPT_EULA": "Y", "MSSQL_SA_PASSWORD": password, "MSSQL_PID": "Developer"},
        "postgres": {"POSTGRES_USER": "route66", "POSTGRES_PASSWORD": password, "POSTGRES_DB": "route66"},
        "rabbit": {"RABBITMQ_DEFAULT_USER": "route66", "RABBITMQ_DEFAULT_PASS": password},
        "mongo": {},
        "sdk": {"BUNDLE_URL": download, "BUNDLE_HASH": digest, "RESULT_URL": upload, "EVIDENCE": binding,
                "TEST_PASSWORD": password, "DOTNET_PROCESSOR_COUNT": "2", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"},
    }
    containers = []
    for name, (cpu, memory) in SIZES.items():
        image = FULL[name]
        if name in ("mongo", "postgres", "rabbit"):
            image = "docker.io/library/" + image
        props = dict(image=image, resources={"requests": dict(cpu=cpu, memoryInGB=memory)},
                     environmentVariables=[dict(name=k, secureValue=v) for k, v in variables[name].items()])
        if name == "mongo":
            props["command"] = ["mongod", "--replSet", "route66", "--bind_ip", "127.0.0.1"]
        elif name == "sdk":
            props["command"] = ["/bin/sh", "-c", START]
        containers.append(dict(name=name, properties=props))
    ownership = tags(record["deployment"], record["candidate"], timestamp(record["created"]),
                     timestamp(record["expires"]), record["release"])
    return dict(location=record["location"], tags=ownership,
                properties=dict(osType="Linux", restartPolicy="Never", containers=containers))


def verify_archive(path, binding, since):
    results = path.parent / "checked"
    results.mkdir(mode=0o700)
    require(path.stat().st_size <= LIMIT, "Oversized result")
    with zipfile.ZipFile(path) as archive:
        files = archive.infolist()
        require(1 < len(files) <= 100 and sum(f.file_size for f in files) <= LIMIT
                and files[0].filename == "binding" and archive.read(files[0]) == binding.encode(),
                "Unbound ACI evidence")
        for i, item in enumerate(files[1:]):
            require(item.filename == f"{i}.trx" and 0 < item.file_size <= LIMIT // 4, "Invalid ACI entry")
            (results / item.filename).write_bytes(archive.read(item))
    check_reports(results)
    summary = verify(results, since, "aci")
    container_sql.verify(results, since, full=True)
    print("ACI provider checks:", summary, flush=True)


def blob(account, operation, *args):
    return capture("az", "storage", "blob", operation, "--account-name", account, "--auth-mode", "login",
                   "--container-name", CONTAINER, "--only-show-errors", *args, timeout=160)


def capability(account, name, permission, deadline, *, create_denied=False):
    expiry = datetime.fromtimestamp(deadline, timezone.utc).strftime("%Y-%m-%dT%H:%MZ")
    allowed = (("results", "w"),) if create_denied else (("suite", "r"), ("results", "c"))
    require((name, permission) in allowed, "Unexpected transfer request")
    token = blob(account, "generate-sas", "--as-user", "--https-only", "--permissions", permission,
                 "--name", name, "--expiry", expiry, "-o", "tsv").decode().strip()
    fields = parse_qs(token, strict_parsing=True, keep_blank_values=True)
    require(all(len(values) == 1 and values[0] for values in fields.values())
            and fields.get("sp") == [permission] and fields.get("sr") == ["b"] and "skoid" in fields
            and fields.get("spr") == ["https"] and "sig" in fields and "se" in fields,
            "Unexpected transfer capability")
    # The CLI accepts minute precision and can serialize the signed expiry with seconds.
    try:
        signed = datetime.fromisoformat(fields["se"][0])
    except ValueError:
        raise ValueError("Invalid transfer expiry") from None
    require(signed.tzinfo is not None and utc() < signed.timestamp() <= deadline,
            "Transfer capability outside the approved window")
    return f"https://{account}.blob.core.windows.net/{CONTAINER}/{name}?{token}"


def result_capability(account, deadline):
    # Exercise the exact signed URL and first-create condition before paying for ACI.
    # Never follow redirects, expose the SAS, or delete a replacement blob.
    for permission in ("c", "w"):
        url = capability(account, "results", permission, deadline, create_denied=permission == "w")
        target = urlsplit(url)
        host = f"{account}.blob.core.windows.net"
        require(target.scheme == "https" and target.netloc == host and target.path == f"/{CONTAINER}/results"
                and target.query and not target.fragment, "Unexpected upload destination")
        connection = http.client.HTTPSConnection(host, timeout=20)
        try:
            connection.request("PUT", target.path + "?" + target.query, b"probe", {
                "If-None-Match": "*", "x-ms-blob-type": "BlockBlob", "x-ms-version": "2023-11-03"})
            response = connection.getresponse()
            if (permission == "c" and response.status == 403 and
                    response.getheader("x-ms-error-code") == "AuthorizationPermissionMismatch"):
                print("Blob create permission declined. Checking write on the same results blob.", flush=True)
                continue
            if response.status != 201:
                print(f"::error::Results upload probe failed (HTTP {response.status}).", flush=True)
                raise ValueError("Upload not confirmed")
            etag = response.getheader("ETag")
            require(etag and etag.startswith('"') and etag.endswith('"'), "Missing probe version")
        finally:
            connection.close()
        blob(account, "delete", "--name", "results", "--if-match", etag)
        print("Verified conditional results upload and removed the probe.", flush=True)
        return url
    raise ValueError("Missing upload permission")


def mutate(scope, target, spec=None):
    # Never retry a write after a transport failure. The recovery inventory
    # checks the exact ARM ID and ownership tags before attempting deletion.
    token = json.loads(capture("az", "account", "get-access-token", "--resource",
                               "https://management.azure.com/", "-o", "json"))
    require(token["subscription"].lower() == scope.subscription and token["tenant"].lower() == scope.tenant,
            "Unexpected ARM context")
    connection = http.client.HTTPSConnection(ARM, timeout=60)
    try:
        connection.request("PUT" if spec else "DELETE", quote(target, safe="/") + "?api-version=" + ACI_API,
                           json.dumps(spec).encode() if spec else None,
                           {"Authorization": "Bearer " + token["accessToken"], "Content-Type": "application/json"})
        response = connection.getresponse()
        require(response.status in ((200, 201, 202) if spec else (200, 202, 204)), "ACI operation failed")
    finally:
        connection.close()


def remove(scope, record):
    if "aci" in scope.inventory(record):
        mutate(scope, record["resources"]["aci"])
        for _ in range(36):
            time.sleep(5)
            if "aci" not in scope.inventory(record):
                return
        raise TimeoutError("Container group still present")


def monitor(scope, record, deadline):
    previous = None
    while utc() < deadline:
        time.sleep(10)
        try:
            group = scope.management(record["resources"]["aci"], ACI_API)
        except Exception:
            print("::error::Unable to read ACI process status.", flush=True)
            raise
        props = group["properties"]
        if props.get("provisioningState") in ("Failed", "Canceled", "Deleting"):
            print("::error::ACI provisioning failed or was interrupted.", flush=True)
        require(group["location"].replace(" ", "").lower() == record["location"]
                and group["tags"].get("run") == record["deployment"] and group["tags"].get("revision") == record["candidate"]
                and props["osType"] == "Linux" and not props.get("initContainers")
                and group["id"].lower() == record["resources"]["aci"].lower()
                and not group.get("identity") and not props.get("ipAddress") and not props.get("volumes")
                and props["restartPolicy"] == "Never", "Unexpected ACI configuration")
        for item in props["containers"]:
            service = item["properties"]
            cpu, memory = SIZES[item["name"]]
            image = service["image"].removeprefix("docker.io/library/")
            require(image == FULL[item["name"]] and not service.get("ports")
                    and service["resources"]["requests"] == dict(cpu=cpu, memoryInGB=memory),
                    "Unexpected image, port or resource allocation")
        states = {item["name"]: item["properties"].get("instanceView", {}).get("currentState", {})
                  for item in props["containers"]}
        for name in SIZES:
            status = states.get(name, {})
            if status.get("state") == "Terminated" and (name != "sdk" or status.get("exitCode") != 0):
                code = status.get("exitCode")
                stage = FAILURES.get(code, "launcher startup") if name == "sdk" else "service stopped"
                safe_code = code if type(code) is int and 0 <= code <= 255 else "unknown"
                print(f"::error::ACI {name} failed at {stage} (exit {safe_code}).", flush=True)
        require(props.get("provisioningState") not in ("Failed", "Canceled", "Deleting"),
                "ACI provisioning interrupted")
        require(states.keys() == SIZES.keys() and len(props["containers"]) == len(states)
                and all(status.get("state") != "Terminated" for name, status in states.items() if name != "sdk"),
                "An ACI service stopped")
        if states["sdk"].get("state") == "Terminated":
            code = states["sdk"].get("exitCode")
            require(type(code) is int and code == 0, "ACI tests failed")
            print("ACI launcher completed successfully.", flush=True)
            return
        running = tuple(name for name in SIZES if states[name].get("state") == "Running")
        if running != previous:
            print("ACI running containers:", ", ".join(running) or "none yet", flush=True)
            previous = running
    print("::error::ACI exceeded its execution deadline.", flush=True)
    raise TimeoutError("ACI deadline exceeded")


def run(scope, record, bundle):
    deadline = min(int(os.environ["TERRAFORM_DEADLINE"]) - 240, record["expires"] - 1800, utc() + 1200)
    require(deadline > utc() + 420, "Insufficient ACI budget")
    account = record["resources"]["storage"].split("/")[-1]
    require(scope.inventory(record) == {"storage", "namespace"} and account != scope.account,
            "ACI requires a fresh workload account")
    with bundle.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    binding = ":".join((record["deployment"], record["candidate"], digest, secrets.token_hex(16)))
    print("Preparing private, single-attempt ACI transfer.", flush=True)
    created = capture("az", "storage", "container", "create", "--name", CONTAINER, "--account-name", account,
                      "--auth-mode", "login", "--public-access", "off", "--only-show-errors", "-o", "json")
    require(json.loads(created)["created"] is True, "Transfer container already exists")
    blob(account, "upload", "--name", "suite", "--file", str(bundle), "--overwrite", "false", "--no-progress")
    spec = specification(record, capability(account, "suite", "r", deadline),
                         result_capability(account, deadline), digest, binding)
    require(scope.inventory(record) == {"storage", "namespace"}, "Unexpected inventory before ACI")
    require(deadline - utc() >= 300, "Too little time left to launch ACI")
    since = timestamp(utc())
    print("Starting isolated ACI provider tests.", flush=True)
    try:
        mutate(scope, record["resources"]["aci"], spec)
        print("Waiting for the ACI test process.", flush=True)
        monitor(scope, record, deadline)
    finally:
        print("Removing the owned ACI group.", flush=True)
        remove(scope, record)
    print("Checking bound ACI results after group deletion.", flush=True)
    path = bundle.parent / "evidence.zip"
    size = int(blob(account, "show", "--name", "results", "--query", "properties.contentLength", "-o", "tsv"))
    require(0 < size <= LIMIT, "Invalid result length")
    blob(account, "download", "--name", "results", "--file", str(path), "--no-progress")
    for name in ("suite", "results"):
        blob(account, "delete", "--name", name)
    print("Validating ACI evidence and provider coverage.", flush=True)
    verify_archive(path, binding, since)
