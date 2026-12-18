"""Phase 9A only. Run sequentially on the local runner's isolated services."""

import hashlib
import json
import math
import re
import shutil
import subprocess
import tempfile
import time
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from statistics import median
from urllib.parse import urlsplit

from compare import compare


ROOT = Path(__file__).resolve().parents[1]
DRIVER = ROOT / "perf/Route66.Perf"
REFERENCES = {"phase5": "81195e6", "phase6": "28dc50c", "candidate": "HEAD"}
RABBIT = ["--external", "--transport", "rabbitmq", "--broker-version", "4.4"]
POOL = ["--pool", "4"]
TUNED = [*POOL, "--inflight", "8", "--queue-limit", "8", "--prefetch", "4"]
COMMON = ["--payload", "1024", "--workers", "4", "--publishers", "8"]
BUDGET_MS = 2000


class EvidenceError(RuntimeError):
    """Messages must never contain exception text, credentials or raw output."""


def check(condition, message):
    if not condition:
        raise EvidenceError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, stderr=subprocess.DEVNULL, text=True).strip()


def local_service(service, setting):
    # Restrict connections to the explicit loopback syntax emitted by the runner.
    if service in ("rabbitmq", "mongodb"):
        parsed = urlsplit(setting)
        scheme = "amqp" if service == "rabbitmq" else "mongodb"
        check(parsed.scheme == scheme and parsed.hostname == "127.0.0.1" and parsed.port
              and parsed.netloc.count("@") <= 1 and "," not in parsed.netloc
              and parsed.netloc.rsplit("@", 1)[-1] == f"127.0.0.1:{parsed.port}"
              and parsed.path == "/" and not parsed.fragment
              and parsed.query == ("" if service == "rabbitmq" else "directConnection=true&replicaSet=route66"),
              "Local broker or store required")
        return
    fields = {}
    for pair in setting.rstrip(";").split(";"):
        key, _, value = pair.partition("=")
        key = key.strip().lower().replace(" ", "")
        check(key not in fields and value and not any(c in value for c in "\"'"), "Ambiguous store endpoint")
        fields[key] = value
    common = {"database", "password", "pooling", "timeout", "commandtimeout", "maxpoolsize"}
    if service == "sqlserver":
        check(fields.keys() <= common | {"server", "userid", "encrypt", "trustservercertificate", "connecttimeout"}
              and re.fullmatch(r"127\.0\.0\.1,[1-9]\d{0,4}", fields.get("server", "")), "Local SQL Server required")
    else:
        check(service == "postgresql" and fields.keys() <= common | {"host", "username", "port", "sslmode"}
              and fields.get("host") == "127.0.0.1" and re.fullmatch(r"[1-9]\d{0,4}", fields.get("port", "")),
              "Local PostgreSQL required")


def environment(env, *services):
    clean = {k: v for k, v in env.items() if not k.upper().startswith(("ROUTE66_", "AZURE_"))}
    for service in services:
        key = "ROUTE66_" + service.upper() + "_CONNECTION_STRING"
        local_service(service, env.get(key, ""))
        clean[key] = env[key]
    return clean


def build_drivers(workspace, env, result):
    # Use one frozen copy of the driver and separate git archives, intermediate files
    # and restore graphs. No checkout, git index changes or writable CI worktrees.
    source = workspace / "driver"
    source.mkdir()
    for pattern in ("*.cs", "*.csproj"):
        for path in DRIVER.glob(pattern):
            shutil.copyfile(path, source / path.name)
    result["driver"] = {path.name: sha(path) for path in source.iterdir()}
    check(not git("status", "--porcelain", "--", "src"), "Unexpected product source changes")
    result["builds"] = {}
    drivers = {}
    for name, ref in REFERENCES.items():
        rev = git("rev-parse", "--verify", ref + "^{commit}")
        folder = workspace / name
        folder.mkdir()
        archive = folder / "source.zip"
        subprocess.run(["git", "archive", "--format=zip", "-o", archive, rev, "src", "LICENSE", "README.md"],
                       cwd=ROOT, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        with zipfile.ZipFile(archive) as files:
            files.extractall(folder)
        project = shutil.copytree(source, folder / "perf/Route66.Perf")
        command = ["dotnet", "build", project, "-c", "Release", "-m:3", "-v:q",
                   "-p:NuGetAudit=false", "-p:SourceRevisionId=" + rev]
        if name == "phase5":
            command.append("-p:Route66Baseline=true")
        result["builds"][name] = {"revision": rev, "tree": git("rev-parse", rev + ":src")}
        proc = subprocess.run(command, env=environment(env), cwd=folder, capture_output=True, timeout=600)
        check(not proc.returncode, f"{name} driver build failed")
        binary = project / "bin/Release/net10.0/Route66.Perf.dll"
        result["builds"][name].update(binarySha256=sha(binary), graphSha256=sha(binary.with_suffix(".deps.json")))
        drivers[name] = binary
    return drivers


def lines(path):
    with path.open(encoding="utf-8") as stream:
        for line in stream:
            yield json.loads(line)


def positive(value):
    return type(value) in (float, int) and math.isfinite(value) and value > 0


def reconcile(data, directory):
    """Match every measured identity to the manifest and both effect slots."""
    plan = data["plan"]
    count = plan["Count"]
    copies = 2 if plan["TwoEffects"] else 1
    check(data["passed"] is True and not data["errors"] and data["outcomes"] == {"Confirmed": count}
          and data["distinct"] == data["expected"] == count * copies
          and count > 0 and plan["Subscribers"] == 1 and not data["missingConfirmed"]
          and not data["unsettled"] and not data["rejected"] and not data["failedSettlements"]
          and not data["skippedSamples"] and (not plan["Ordered"] or not data["sequenceGaps"]),
          "Delivery, settlement or ordering failure")
    manifest = lines(directory / "manifest.jsonl")
    delivered = lines(directory / "deliveries.jsonl")
    frequency = data["machine"]["Frequency"]
    check(positive(frequency), "Invalid measurement clock")
    repeated = late = late_at_send = late_at_offer = 0
    worst = None
    for i in range(count + plan["Warmup"]):
        item = next(manifest, None)
        check(item and item["id"] == f"{directory.name}-{i}" and item["producer"] == plan["Producer"]
              and item["subscribers"] == 1 and item["effectsPerSubscriber"] == copies
              and item["warmup"] is (i >= count), "Unexpected input manifest")
        if i >= count:
            continue
        row = next(delivered, None)
        check(row and row["id"] == item["id"] and row["subscriber"] == 0 and row["outcome"] == "Confirmed"
              and row["First"] > 0 and (row["Second"] > 0) == plan["TwoEffects"]
              and (plan["Direct"] or row["Settled"] > 0) and not row["Rejected"]
              and not row["FailedSettlements"] and row["Duplicates"] >= 0,
              "Missing, duplicate or failed delivery")
        if i == 0:
            start = row["Intended"]
        effect = max(row["First"], row["Second"])
        check(0 < start + item["dueTicks"] == row["Intended"] <= row["Offered"] <= row["Started"] < row["Ended"]
              and row["Started"] < row["First"] and (not plan["TwoEffects"] or row["Started"] < row["Second"])
              and (plan["Direct"] or row["Started"] < row["Acknowledged"] <= row["Ended"]
                   and row["Started"] < row["Settled"]), "Missing or inconsistent delivery timestamps")
        elapsed = effect - row["Intended"]
        if elapsed * 1000 > BUDGET_MS * frequency:
            late += 1
            late_at_offer += (row["Offered"] - row["Intended"]) * 1000 > BUDGET_MS * frequency
            late_at_send += (row["Started"] - row["Intended"]) * 1000 > BUDGET_MS * frequency
        if worst is None or elapsed > worst[0]:
            worst = elapsed, i, row, effect
        repeated += row["Duplicates"]
    check(next(manifest, None) is None and next(delivered, None) is None
          and repeated == data["duplicates"], "Inconsistent manifest or duplicate attempts")
    for name in (("effect",) if plan["Direct"] else ("effect", "sendToAcknowledgement", "settlement")):
        distribution = data["latencyMs"][name]
        check(distribution and distribution["count"] == count and positive(distribution["p99"]),
              "Incomplete latency measurement")
    # Nearest-rank p99 may exclude at most floor(count/100) of the slowest inputs.
    check((late > count // 100) == (data["latencyMs"]["effect"]["p99"] > BUDGET_MS),
          "Effect latency budget disagrees with raw deliveries")
    result = {"inputs": count, "effects": data["distinct"], "duplicateAttempts": repeated,
              "rejected": data["rejected"], "sequenceGaps": data["sequenceGaps"],
              "lateEffects": late, "lateAtOffer": late_at_offer, "lateAtSendStart": late_at_send}
    if not plan["Direct"]:
        elapsed, index, row, effect = worst
        # Use one input throughout. Confirmation and delivery may race.
        result["slowestEffectMs"] = {
            "index": index, "effect": elapsed * 1000 / frequency,
            "offerDelay": (row["Offered"] - row["Intended"]) * 1000 / frequency,
            "publisherQueue": (row["Started"] - row["Offered"]) * 1000 / frequency,
            "sendToAcknowledgement": (row["Acknowledged"] - row["Started"]) * 1000 / frequency,
            "effectMinusAcknowledgement": (effect - row["Acknowledged"]) * 1000 / frequency,
            "settlementMinusEffect": (row["Settled"] - effect) * 1000 / frequency,
        }
    return result


def memory(resources, windows, extended):
    check(len(resources) == 2 and all(sum(k.startswith(role) for k in resources) == 1
                                      for role in ("producer-", "consumer-0-")), "Missing soak processes")
    result = {}
    for name, sample in resources.items():
        key = name.removesuffix(".resources.json")
        before, after = sample["heapChecks"]
        check(0 < before["Collection"] < after["Collection"] and min(before["RetainedBytes"], after["RetainedBytes"]) > 0,
              "Missing equivalent diagnostic collections")
        item = {"retainedBefore": before["RetainedBytes"], "retainedAfter": after["RetainedBytes"],
                "decision": "unverified"}
        if extended:
            check(set(windows or {}) == set(k.removesuffix(".resources.json") for k in resources),
                  "Missing soak windows or unexpected process")
            window = windows[key]
            if window and min(window["initialSamples"], window["finalSamples"]) >= 810:
                check(all(type(window[k]) is int and window[k] > 0 for k in ("initial", "final")),
                      "Invalid heap measurement")
                item["window"] = window
                if window["final"] > 1.1 * window["initial"]:
                    item["decision"] = "failed"
                elif window["fullCollectionsInBothWindows"] is True:
                    item["decision"] = "passed"
        result[key] = item
    return result


def bounds(directory, data):
    plan = data["plan"]
    roles = ["producer-"] + ([] if plan["Direct"] else [f"consumer-{i}-" for i in range(plan["Replicas"])])
    check(len(data["resources"]) == len(roles)
          and all(sum(k.startswith(role) for k in data["resources"]) == 1 for role in roles),
          "Missing process shutdown evidence")
    result = {}
    for name in data["resources"]:
        key = name.removesuffix(".resources.json")
        metrics = json.loads((directory / (key + ".metrics.json")).read_text(encoding="utf-8"))
        final = None
        for sample in lines(directory / (key + ".jsonl")):
            final = sample
        check(final and final["activeCallbacks"] == 0, "Outstanding callbacks at shutdown")
        if not key.startswith("producer-"):
            continue
        if plan["Pool"]:
            created = metrics.get("route66.rabbitmq.channels.created", {}).get("Sum")
            discarded = metrics.get("route66.rabbitmq.channels.discarded", {}).get("Sum")
            check(positive(created) and created == discarded, "Pooled channels remain unaccounted for")
        for metric, option in (("rabbitmq.channels.in_use", "Pool"), ("admission.inflight", "Inflight"),
                               ("admission.queued", "QueueLimit")):
            counter = metrics.get("route66." + metric)
            if option in ("Pool", "Inflight") and plan[option]:
                check(counter and counter["Samples"] > 0 and counter["Maximum"] > 0,
                      "Required capacity counter unavailable")
            if counter:
                peak = counter["Maximum"]
                check(counter["Sum"] == 0 and peak <= plan[option], "Leaked or excessive admission or rental")
                result[option] = peak
    return result


def broker_bounds(plan, samples, final):
    check(final["connections"] == final["channels"] == 0, "Outstanding broker resources")
    check(samples and plan["Replicas"] == plan["Subscribers"] == 1, "Unexpected broker topology")
    maxima = {key: max(row[key] for row in samples) for key in ("channels", "connections")}
    # EnsureCreated uses the consumer's publishing connection. Its separate
    # receiving connection and the producer each add one. One channel receives
    # while each pool slot (or each unpooled publisher) can hold a send channel.
    check(0 < maxima["connections"] <= 3 and 0 < maxima["channels"] <= 1 + (plan["Pool"] or plan["Publishers"]),
          "Broker resource bounds unverified")
    return maxima


def cleanup(directory, data):
    samples = list(lines(directory / "work.jsonl"))
    expected = data["plan"]["Expired"]
    peak = max((s["worker"] or {}).get("Purged", 0) for s in samples)
    check(samples[0]["work"]["Expired"] >= expected and peak >= expected
          and min(s["work"]["Expired"] for s in samples[1:]) < expected, "No aged receipt progress")
    # Driver shutdown also checks the foreign owner, quarantine, pending parent and future child.
    return {"expiredAtStart": samples[0]["work"]["Expired"], "purged": peak,
            "expiredAtStop": samples[-1]["work"]["Expired"]}


def execute(driver, revision, directory, env, args, *, interrupt=None, seconds=180, broker_sample=None):
    directory.mkdir()
    command = ["dotnet", driver, "--revision", revision, "--output", directory, *args]
    samples = []
    interruption = None
    deadline = time.monotonic() + seconds
    # Avoid measuring provisioning. A short validation run still needs at least
    # one observation while the warmed client and consumer are both connected.
    next_sample = time.monotonic() + 2
    with subprocess.Popen(command, env=env, cwd=directory, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as child:
        try:
            while child.poll() is None:
                check(time.monotonic() < deadline, "Driver deadline reached")
                if interrupt:
                    marker = next(directory.glob("perf*/fault-start"), None)
                    if marker:
                        started = time.monotonic()
                        paused_ms = interrupt()
                        interruption = {"callbackMs": (time.monotonic() - started) * 1000}
                        if paused_ms is not None:
                            check(positive(paused_ms), "Invalid broker pause measurement")
                            interruption["pausedMs"] = paused_ms
                        marker.with_name("broker-restored").touch(exist_ok=False)
                        interrupt = None
                if broker_sample and time.monotonic() >= next_sample:
                    observation = broker_sample()
                    samples.append({k: int(observation[k]) for k in ("connections", "channels")})
                    next_sample = time.monotonic() + (30 if seconds >= 7200 else 1)
                time.sleep(0.1 if interrupt else 0.5)
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()
                # The consumer exits on EOF from its parent. Give it time to stop
                # and release the private build directory even on callback failure.
                if any(directory.glob("perf*/consumer-*.jsonl")):
                    for _ in range(100):
                        if any(directory.glob("perf*/consumer-*.resources.json")):
                            break
                        time.sleep(.1)
    check(not interrupt, "Broker interruption did not execute")
    if samples:
        (directory / "broker.json").write_text(json.dumps(samples), encoding="utf-8")
    reports = list(directory.glob("perf*/summary.json"))
    check(len(reports) == 1 and child.returncode == 0, "Driver failed or produced no unique summary")
    path = reports[0]
    data = json.loads(path.read_text(encoding="utf-8"))
    check(data["plan"]["Revision"] == revision and data["plan"]["RunId"] == path.parent.name,
          "Mismatched driver revision or run identity")
    if interruption is not None:
        directory = path.parent
        start = int((directory / "fault-start").read_text(encoding="utf-8"))
        end = int((directory / "fault-end").read_text(encoding="utf-8"))
        check(end > start and data["plan"]["Fault"] == "interrupt", "Missing broker restoration evidence")
        frequency = data["machine"]["Frequency"]
        intended = next(lines(directory / "deliveries.jsonl"))["Intended"]
        interruption.update(requestAtMs=(start - intended) * 1000 / frequency,
                            restorationObservedAtMs=(end - intended) * 1000 / frequency)
        data["interruption"] = interruption
    return data, path.parent


def decision(groups, controls):
    """Compare the three modes for one offered rate. A sample is not a capacity claim."""
    check(len(controls) == 3 and set(groups) == {"baseline", "disabled", "tuned"}
          and all(len(group) == 3 for group in groups.values()), "Incomplete comparison")
    for row in [*controls, *(row for values in groups.values() for row in values)]:
        for value in (row["effectsPerSecond"], row["cpuMsPerEffect"], row["latencyMs"]["effect"]["p99"],
                      row["latencyMs"]["settlement"]["p99"]):
            check(positive(value), "Missing measurement")
    comparison = compare(groups, BUDGET_MS)
    # All six runs use the same binary and arguments. A shift between the
    # rotating baseline and the end-of-round controls is noise too.
    repeats = [*controls, *groups["baseline"]]
    metrics = {"effectsPerSecond": [r["effectsPerSecond"] for r in repeats],
               "cpuMsPerEffect": [r["cpuMsPerEffect"] for r in repeats],
               "p99ms": [r["latencyMs"]["effect"]["p99"] for r in repeats]}
    comparison["controlSpread"] = {key: (max(values) - min(values)) / median(values)
                                   for key, values in metrics.items()}
    comparison["noisy"] = max(comparison["controlSpread"].values()) > .05
    comparison["slowestP99ms"] = {key: max(r["latencyMs"]["effect"]["p99"] for r in rows)
                                   for key, rows in groups.items()}
    comparison["cpuImproved"] = comparison["tuned"]["cpuMsPerEffect"] <= .9 * comparison["baseline"]["cpuMsPerEffect"]
    return comparison


def sustained_rates(rates, mode):
    """Stop crediting a repetition at its first missed step."""
    best = [0] * 3
    previous = 0
    for rate in sorted(rates):
        rows = rates[rate][mode]
        check(len(rows) == 3, "Incomplete rate step")
        check(all(positive(r["effectsPerSecond"]) and positive(r["latencyMs"]["effect"]["p99"])
                  and positive(r["latencyMs"]["settlement"]["p99"]) for r in rows), "Missing rate measurement")
        for i, row in enumerate(rows):
            if (best[i] == previous and row["effectsPerSecond"] >= .95 * rate
                    and row["latencyMs"]["effect"]["p99"] <= BUDGET_MS
                    and row["latencyMs"]["settlement"]["p99"] <= BUDGET_MS):
                best[i] = rate
        previous = rate
    return best


def sustainable(rates, mode):
    """The overload reference must hold for every repetition."""
    return min(sustained_rates(rates, mode))


def comparisons(trial, result):
    for old, new in (("phase5", "phase6"), ("phase5", "candidate"), ("phase6", "candidate")):
        label = old + "-" + new
        comparison = result.setdefault("comparisons", {})[label] = {"rates": {}}
        variants = {"baseline": (old, []), "disabled": (new, []), "tuned": (new, POOL)}
        rates = {}
        for rate in (100, 150, 225, 340, 510, 765, 1150):
            groups = rates[rate] = {name: [] for name in variants}
            args = [*RABBIT, *COMMON, "--warmup", "100", "--count", "3000", "--rate", str(rate),
                    "--arrival-queue", "2048"]
            controls = []
            names = list(variants)
            for i in range(3):
                prefix = f"{label}-{rate}-{i + 1}-"
                for mode in names[i:] + names[:i]:
                    driver, tuning = variants[mode]
                    groups[mode].append(trial(prefix + mode, driver, [*args, *tuning]))
                controls.append(trial(prefix + "control", old, args))
            comparison["rates"][str(rate)] = decision(groups, controls)
            if rate >= 150 and all(sustainable(rates, mode) < rate for mode in variants):
                break
        capacity = comparison["stableThrough"] = {name: sustainable(rates, name) for name in variants}
        # A reference passing 100/s but missing 150/s may sustain 149/s.
        # Compare against the first missed step to avoid crediting the gap.
        typical = comparison["medianStableThrough"] = {
            name: median(sustained_rates(rates, name)) for name in variants}
        ceiling = next((r for r in sorted(rates) if r > typical["baseline"]), None)
        improvement = ceiling is not None and typical["tuned"] * 10 >= ceiling * 11
        comparison["throughputImproved"] = improvement
        targets = [comparison["rates"][str(rate)] for rate in (100, 150)]
        if not all(row["tunedWithinBudget"] for row in targets):
            comparison["decision"] = "failed"
        elif not capacity["baseline"] or any(row["noisy"] for row in comparison["rates"].values()):
            comparison["decision"] = "inconclusive"
        elif not (capacity["disabled"] >= .95 * capacity["baseline"] and capacity["tuned"] >= 150
                  and all(row["disabledWithinTolerance"] for row in targets)):
            comparison["decision"] = "failed"
        elif not improvement and not all(row["cpuImproved"] for row in targets):
            comparison["decision"] = "inconclusive" if typical["tuned"] > typical["baseline"] else "failed"
        else:
            comparison["decision"] = "passed"


def tuned_misses(runs):
    """Successful reconciliation alone does not satisfy the per-trial latency objective."""
    missed = {}
    for name, run in runs.items():
        if "--pool" not in run["args"]:
            continue
        p99 = run["latencyMs"]["effect"]["p99"]
        check(positive(p99), "Missing tuned p99")
        if p99 > BUDGET_MS:
            missed[name] = p99
    return missed


def verify_interruption(measurement):
    # A diagnostic no-op or shorter pause must never satisfy a certification run.
    hold = measurement.get("pausedMs")
    check(positive(hold) and hold >= 3000 and positive(measurement.get("callbackMs"))
          and measurement["callbackMs"] >= hold, "Missing or shortened broker pause")


def workloads(trial, result, extended, interrupt, broker_sample):
    if extended:
        comparisons(trial, result)
    else:
        for name in REFERENCES:
            trial(name, name, [*RABBIT, *COMMON, "--warmup", "10", "--count", "50", "--rate", "100"])
    soaks = (("phase5", []), ("phase6", []), ("candidate", TUNED)) if extended else (("candidate", TUNED),)
    for name, tuning in soaks:
        trial(name + "-soak", name, [*RABBIT, *COMMON, "--profile", "soak", "--duration", "7200" if extended else "5",
                                     "--rate", "10", "--arrival-queue", "64", "--warmup", "1500" if extended else "10",
                                     "--heap-check", *tuning], seconds=8000 if extended else 180,
              broker_sample=broker_sample)

    rate = result["comparisons"]["phase6-candidate"]["stableThrough"]["tuned"] if extended else 10
    check(rate > 0, "No stable overload reference")
    for fault in ("none", "restart", "slow", "interrupt"):
        extra = []
        if fault in ("restart", "slow"):
            extra.extend(["--receipt", "inbox", "--store", "postgresql"])
        if fault == "slow":
            extra.extend(["--slow-ms", "100"])
        if fault == "interrupt":
            check(callable(interrupt), "Isolated broker interrupt unavailable")
        trial("overload-" + fault, "candidate",
              [*RABBIT, *COMMON, *TUNED, "--profile", "overload", "--rate", str(rate),
               "--duration", "60" if extended else "1", "--fault", fault, "--fault-seconds",
               "10" if extended else "1", "--arrival-queue", "2048", *extra],
              interrupt=interrupt if fault == "interrupt" else None, seconds=1000 if extended else 180)

    for store in ("sqlserver", "postgresql", "mongodb"):
        for receipt in ("inbox", "outbox"):
            trial(f"cleanup-{store}-{receipt}", "candidate",
                  ["--external", "--profile", "cleanup", "--store", store, "--receipt", receipt,
                   "--expired", "500" if extended else "10", "--rate", "50" if extended else "5",
                   "--count", "600" if extended else "15", "--pages", "4", "--page-size", "25"])


def run(output: Path, env: dict[str, str], *, extended: bool = False, interrupt=None, broker_sample=None) -> dict:
    """Require an empty private directory. Never infer service access from os.environ."""
    output = output.resolve()
    check(output.is_dir() and not any(output.iterdir()), "A fresh performance directory is required")
    result = {"status": "failed", "profile": "extended" if extended else "validation",
              "capacity": "unverified", "startedUtc": datetime.now(timezone.utc).isoformat(), "runs": {},
              "effectBudgetMs": BUDGET_MS, "tunedP99MissesMs": {}}
    try:
        services = ("rabbitmq", "postgresql", "sqlserver", "mongodb")
        environment(env, *services)
        with tempfile.TemporaryDirectory(prefix="r9-") as tmp:
            drivers = build_drivers(Path(tmp), env, result)

            def trial(name, driver, args, **kwargs):
                record = result["runs"][name] = {"driver": driver, "args": args, "status": "failed"}
                used = ["rabbitmq"] if "rabbitmq" in args else []
                if "--store" in args:
                    used.append(args[args.index("--store") + 1])
                data, path = execute(drivers[driver], result["builds"][driver]["revision"], output / name,
                                     environment(env, *used), args, **kwargs)
                record.update(reconcile(data, path))
                record["latencyMs"] = data["latencyMs"]
                result["tunedP99MissesMs"].update(tuned_misses({name: record}))
                if kwargs.get("interrupt"):
                    record["interruption"] = data.get("interruption", {})
                    verify_interruption(record["interruption"])
                record["peaks"] = bounds(path, data)
                record["effectsPerSecond"] = data["effectsPerSecond"]
                record["cpuMsPerEffect"] = data["cpuMsPerEffect"]
                plan = data["plan"]
                if plan["Profile"] == "soak":
                    record["memory"] = memory(data["resources"], data["heap"], extended)
                    if broker_sample:
                        final = broker_sample()
                        samples = json.loads((output / name / "broker.json").read_text(encoding="utf-8"))
                        record["brokerMax"] = broker_bounds(plan, samples, final)
                        record["brokerAfterShutdown"] = {key: final[key] for key in ("channels", "connections")}
                if plan["Profile"] == "overload":
                    check(0 <= data["burstDrainSeconds"] <= 300, "Backlog did not drain in five minutes")
                    record["drainSeconds"] = data["burstDrainSeconds"]
                if plan["Cleanup"]:
                    record["maintenance"] = cleanup(path, data)
                record["status"] = "passed"
                return record

            workloads(trial, result, extended, interrupt, broker_sample)
            result["status"] = "passed"
            if extended:
                decisions = [row["decision"] for row in result["comparisons"].values()]
                decisions.extend(item["decision"] for row in result["runs"].values()
                                 for item in row.get("memory", {}).values())
                if result["tunedP99MissesMs"] or "failed" in decisions:
                    result["status"] = result["capacity"] = "failed"
                elif not broker_sample or any(v != "passed" for v in decisions):
                    result["status"] = result["capacity"] = "inconclusive"
                else:
                    result["capacity"] = "passed"
    except Exception as error:
        result["reason"] = str(error) if isinstance(error, EvidenceError) else type(error).__name__
    finally:
        result["finishedUtc"] = datetime.now(timezone.utc).isoformat()
        result["sha256"] = {path.relative_to(output).as_posix(): sha(path)
                            for path in output.rglob("*") if path.is_file()}
        (output / "performance.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return result
