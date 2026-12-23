"""Exercise two local packed applications and reconcile worker exits against independent state."""

import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, ExitStack
from hashlib import sha256, sha512
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
from time import monotonic
from uuid import uuid4
from xml.etree import ElementTree as ET
import zipfile


SOURCE = Path(__file__).resolve().parents[2] / "build/CertificationDrill"
PACKAGES = ("RabbitMq.Extensions.Microsoft.DependencyInjection", "Inbox.PostgreSql", "Outbox.PostgreSql")
ENDPOINTS = ("board", "mail")
OLD, NEW = "v1", "v2"
CASES = ("control", "before-commit", "after-commit", "after-confirm", "upgrade", "new-contract", "backup-rollback")


class DrillError(RuntimeError):
    pass


def require(valid, reason):
    if not valid:
        raise DrillError(reason)


def validate_targets(env):
    """Accept only the two generated loopback formats, before compiling or starting a worker."""
    formats = {
        "RABBITMQ": r"amqp://[A-Za-z0-9]+:[A-Za-z0-9]+@127\.0\.0\.1:([1-9][0-9]{0,4})/?",
        "POSTGRESQL": r"Host=127\.0\.0\.1;Port=([1-9][0-9]{0,4});Username=[A-Za-z0-9]+;"
                      r"Password=[A-Za-z0-9]+;Database=[A-Za-z0-9]+",
    }
    for provider, pattern in formats.items():
        name = f"ROUTE66_{provider}_CONNECTION_STRING"
        require([key for key in env if key.upper() == name] == [name], "Missing or ambiguous local target")
        match = re.fullmatch(pattern, env[name])
        require(match and int(match[1]) <= 65535, "Expected an isolated loopback target")


def local_config(pack_root):
    config = pack_root / "NuGet.Config"
    require(config.is_file(), "Missing smoke consumer configuration")
    sources = ET.parse(config).findall("./packageSources")
    require(len(sources) == 1 and [item.tag for item in sources[0]] == ["clear", "add", "add"],
            "Unexpected package sources")
    paths = {item.attrib["key"]: Path(item.attrib["value"]) for item in sources[0].findall("add")}
    require(set(paths) == {"local", "thirdparty"} and paths["local"] == pack_root / "feed"
            and all(p.is_absolute() and not p.anchor.startswith(("\\\\", "//")) and "%" not in str(p) and p.is_dir()
                    for p in paths.values()), "Expected the local smoke package sources")
    return config


def build_workers(pack_root, work, env):
    """Pin both builds to the verified private feed, including transitive Route66 packages."""
    config = local_config(pack_root)
    build_env = {key: value for key, value in env.items() if not key.upper().startswith("ROUTE66_")}
    versions = {}
    hashes = {}
    for package in (pack_root / "feed").glob("Late4dTrain.Route66.*.nupkg"):
        with zipfile.ZipFile(package) as archive:
            nuspec, = [name for name in archive.namelist() if name.endswith(".nuspec")]
            metadata = ET.fromstring(archive.read(nuspec)).find("{*}metadata")
            name = metadata.findtext("{*}id")
            version = metadata.findtext("{*}version")
            require(name not in versions, "Ambiguous private feed")
            versions[name] = version
            hashes[name + "/" + version] = base64.b64encode(sha512(package.read_bytes()).digest()).decode()
    binaries = {}
    for revision in (OLD, NEW):
        directory = work / revision
        directory.mkdir()
        for source in SOURCE.glob("*.cs"):
            shutil.copyfile(source, directory / source.name)
        project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
        properties = ET.SubElement(project, "PropertyGroup")
        for key, value in {"TargetFramework": "net10.0", "OutputType": "Exe", "Nullable": "enable",
                           "ImplicitUsings": "enable", "TreatWarningsAsErrors": "true",
                           "DefineConstants": revision.upper(), "NuGetAudit": "false"}.items():
            ET.SubElement(properties, key).text = value
        items = ET.SubElement(project, "ItemGroup")
        for suffix in PACKAGES:
            name = "Late4dTrain.Route66." + suffix
            require(name in versions, "Incomplete private feed")
            ET.SubElement(items, "PackageReference", Include=name, Version="[" + versions[name] + "]")
        ET.SubElement(items, "PackageReference", Include="Microsoft.Extensions.DependencyInjection", Version="10.0.12")
        ET.ElementTree(project).write(directory / "Drill.csproj")
        build = subprocess.run(["dotnet", "build", "Drill.csproj", "-c", "Release", "--nologo",
                                f"-p:RestoreConfigFile={config}", f"-p:RestorePackagesPath={pack_root / 'packages'}"],
                               cwd=directory, env=build_env, capture_output=True, timeout=120)
        if build.returncode:
            codes = re.findall(rb"error ((?:CS|MSB|NU|NETSDK)\d+)", build.stdout + build.stderr)
            raise DrillError("Drill build failed " + ", ".join(sorted(set(c.decode() for c in codes))))
        assets = json.loads((directory / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        for key, entry in assets["libraries"].items():
            if key.startswith("Late4dTrain.Route66."):
                require(key in hashes and entry["sha512"] == hashes[key], "Unverified Route66 package")
        binaries[revision] = directory / "bin/Release/net10.0/Drill.dll"
    require(binaries[OLD].read_bytes() != binaries[NEW].read_bytes(), "Expected distinct worker binaries")
    return binaries


def reconcile(snapshot, messages, expected, pending=0, leased=0):
    """The external ledger is authoritative. A committed receipt is verified for every effect by the observer."""
    require(snapshot["orders"] == messages and len(set(messages)) == len(messages), "Producer identity mismatch")
    require(snapshot["rows"] == len(messages) and snapshot["complete"] == len(messages) - pending
            and snapshot["pending"] == pending and snapshot["leases"] == leased, "Unexpected outbox position")
    require(snapshot["effects"] == expected, "Missing, duplicate, foreign or incorrectly handled effect")


class Drill:
    def __init__(self, workers, output, env):
        self.workers, self.output, self.env = workers, output, env
        self.run_id = uuid4().hex
        self.messages, self.effects, self.records = [], [], []

    def command(self, action, *args, version=NEW, copy="live"):
        return ["dotnet", str(self.workers[version]), action, self.run_id, copy, *(str(a) for a in args)]

    @staticmethod
    def result(action, code, stdout, expected=0):
        require(code == expected, f"Unexpected {action} worker exit {code}, expected {expected}")
        if expected:
            return None
        try:
            result = json.loads(stdout)
        except (ValueError, UnicodeError):
            raise DrillError("Invalid worker response") from None
        require(isinstance(result, dict), "Missing worker result")
        return result

    def call(self, action, *args, version=NEW, copy="live", expected=0):
        result = subprocess.run(self.command(action, *args, version=version, copy=copy), env=self.env,
                                capture_output=True, timeout=40)
        return self.result(action, result.returncode, result.stdout, expected)

    @contextmanager
    def installed_reader(self, endpoint):
        """Hold a real consumer open before starting an upgraded writer."""
        command = self.command("consume", endpoint, "waiting", 1)
        with subprocess.Popen(command, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as reader:
            with ThreadPoolExecutor(max_workers=1) as executor:
                try:
                    signal = executor.submit(reader.stdout.readline).result(timeout=20)
                    require(signal.strip() == b"ready", "New reader did not start")
                    yield
                    stdout, _ = reader.communicate(timeout=30)
                    self.confirm(self.result("consume", reader.returncode, stdout))
                finally:
                    if reader.poll() is None:
                        reader.kill()
                        reader.wait(timeout=10)

    @staticmethod
    def confirm(result, copies=1, skipped=0, rejected=0):
        require(result == {"acknowledgements": copies - rejected, "rejections": rejected, "skipped": skipped},
                "Unexpected settlement or duplicate count")

    def consume(self, endpoint, version, mode="normal", copies=1, skipped=0, copy="live"):
        result = self.call("consume", endpoint, mode, copies, version=version, copy=copy)
        self.confirm(result, copies, skipped, int(endpoint == "stale"))

    def inspect(self, copies=0, wire=OLD, depth=0, pending=0, leased=0, copy="live", extra=()):
        snapshot = self.call("inspect", copy=copy)
        expected = sorted([*self.effects, *extra], key=lambda row: (row["position"], row["endpoint"]))
        reconcile(snapshot, self.messages, expected, pending, leased)
        require(snapshot["depths"] == {"board": depth, "mail": depth, "audit": copies}, "Unexpected broker depth")
        for publication in snapshot["published"]:
            require(publication == {"message": self.messages[-1], "wire": "drill.placed." + wire},
                    "Broker identity or contract changed")
        require(len(snapshot["published"]) == copies, "Missing independent broker observation")

    def effect(self, endpoint, handler, channel=None):
        return {"endpoint": endpoint, "position": len(self.messages), "message": self.messages[-1],
                "handler": handler, "channel": channel}

    def record(self, entry):
        self.records.append(entry)
        with (self.output / "ledger.jsonl").open("a", encoding="utf-8") as ledger:
            ledger.write(json.dumps(entry, sort_keys=True) + "\n")

    def exercise(self, case, writer=OLD, dispatcher=OLD, reader=OLD):
        position = len(self.messages) + 1
        restore = case == "backup-rollback"
        upgrade = case == "upgrade"
        uncertain = case == "after-confirm"
        crash = case in ("before-commit", "after-commit")
        self.record({"case": case, "producer": "producer", "stream": "orders", "position": position,
                     "expected": ENDPOINTS, "disposition": "offered"})
        message = self.call("stage", position, version=writer)["message"]
        require(re.fullmatch(r"[A-F0-9]{64}", message), "Invalid synthetic identity")
        self.messages.append(message)
        self.record({"case": case, "position": position, "identitySha256": message, "disposition": "staged"})
        self.inspect(pending=1)
        start = monotonic()
        if restore:
            self.call("restore", copy="restored")
            self.inspect(pending=1, copy="restored")
            self.call("dispatch", "normal", version=OLD, copy="restored")
            self.inspect(copies=1, depth=1, copy="restored")
            for endpoint in ENDPOINTS:
                self.consume(endpoint, OLD, copy="restored")
            self.inspect(copy="restored", extra=[self.effect(endpoint, OLD) for endpoint in ENDPOINTS])

        if uncertain:
            self.call("dispatch", "crash", version=dispatcher, expected=83)
            start = monotonic()
            self.inspect(copies=1, depth=1, pending=1, leased=1)
        copies = 2 if uncertain else 1
        if upgrade:
            self.call("attach")
            with ExitStack() as readers:
                for endpoint in ENDPOINTS:
                    readers.enter_context(self.installed_reader(endpoint))
                self.call("dispatch", "normal", version=dispatcher)
            self.consume("stale", OLD)
            self.call("detach")
            self.effects.extend(self.effect(endpoint, NEW, "converted") for endpoint in ENDPOINTS)
            self.inspect(copies=1, wire=dispatcher)
        else:
            channel = "native" if writer == NEW else None
            self.call("dispatch", "normal", version=dispatcher)
            self.inspect(copies=1, depth=copies, wire=dispatcher)
            if crash:
                committed = case == "after-commit"
                self.call("consume", "board", "after" if committed else "before", 1,
                          version=OLD, expected=82 if committed else 81)
                start = monotonic()
                self.inspect(depth=1, extra=[self.effect("board", OLD)] if committed else [])
                self.consume("board", NEW, "unreadable" if committed else "normal", skipped=int(committed))
                self.effects.append(self.effect("board", OLD if committed else NEW))
            else:
                self.consume("board", reader, copies=copies, skipped=copies - 1)
                self.effects.append(self.effect("board", reader, channel))
            self.consume("mail", reader, copies=copies, skipped=copies - 1)
            self.effects.append(self.effect("mail", reader, channel))
            self.inspect()
        self.record({"case": case, "position": position, "identitySha256": message, "writer": writer,
                     "dispatcher": dispatcher, "owner": "board" if crash else "producer",
                     "checkpoint": 1, "publications": copies, "acknowledgements": copies * 2,
                     "deliveryAttempts": copies * 2 + int(crash) + int(upgrade),
                     "unsettledAtExit": int(crash), "duplicateReceipts": (copies - 1) * 2 + int(case == "after-commit"),
                     "staleRejections": int(upgrade), "effects": self.effects[-2:], "restoredEffects": 2 if restore else 0,
                     "disposition": "reconciled", "elapsedMs": round((monotonic() - start) * 1000)})

    def execute(self):
        self.call("setup")
        self.exercise("control")
        self.exercise("before-commit")
        self.exercise("after-commit")
        self.exercise("after-confirm")
        self.exercise("upgrade", dispatcher=NEW, reader=NEW)
        self.exercise("new-contract", writer=NEW, dispatcher=NEW, reader=NEW)
        self.exercise("backup-rollback")
        ledger = (self.output / "ledger.jsonl").read_bytes()
        expected = [(case, position, step) for position, case in enumerate(CASES, 1)
                    for step in ("offered", "staged", "reconciled")]
        require([(r["case"], r["position"], r["disposition"]) for r in self.records] == expected
                and len(self.messages) == len(CASES) and len(self.effects) == len(CASES) * len(ENDPOINTS),
                "Incomplete recovery cases")
        require(ledger.splitlines() == [json.dumps(r, sort_keys=True).encode() for r in self.records],
                "Incomplete or inconsistent recovery ledger")
        return {"status": "passed", "run": self.run_id, "inputs": len(self.messages),
                "effects": len(self.effects), "lost": 0, "duplicateEffects": 0,
                "ledgerSha256": sha256(ledger).hexdigest(),
                "workers": {version: sha256(path.read_bytes()).hexdigest() for version, path in self.workers.items()},
                "cases": [record for record in self.records if record["disposition"] == "reconciled"]}


def run(pack_root: Path, output: Path, env: dict[str, str]) -> dict:
    validate_targets(env)
    require(output.is_dir() and not any(output.iterdir()), "Use a fresh drill directory")
    with tempfile.TemporaryDirectory(prefix="local-drill-", dir=pack_root) as work:
        workers = build_workers(pack_root.resolve(), Path(work).resolve(), env)
        return Drill(workers, output, env).execute()
