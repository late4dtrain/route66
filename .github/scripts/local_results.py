"""Validate one fresh Release TRX set. Do not copy test arguments or failure text to reports."""

import hashlib
import stat
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path
from xml.etree import ElementTree as ET

SOLUTION = Path(__file__).resolve().parents[2] / "src" / "Route66.slnx"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def utc(value):
    stamp = datetime.fromisoformat(value)
    require(stamp.tzinfo is not None, "TRX timestamps must include a UTC offset")
    return stamp.astimezone(timezone.utc)


def assemblies(solution=SOLUTION):
    return {Path(p.attrib["Path"]).stem.lower() + ".dll" for p in ET.parse(solution).iter("Project")
            if p.attrib["Path"].endswith(".Tests.csproj")}


def validate(directory, since, expected=None, *, live=False):
    expected = assemblies() if expected is None else expected
    require(expected, "Missing test assembly inventory")
    seen, executions = {}, set()
    now = datetime.now(timezone.utc)
    budget = 32 * 1024 * 1024
    for path in directory.iterdir() if live else directory.glob("*.trx"):
        if live:
            # The container has exited. A symlink or FIFO must never be opened
            # by the host, even if the candidate gave it a valid TRX filename.
            info = path.lstat()
            budget -= info.st_size
            require(path.suffix == ".trx" and stat.S_ISREG(info.st_mode) and info.st_nlink == 1
                    and 0 < info.st_size <= 8 * 1024 * 1024 and budget >= 0, "Invalid live result file")
        data = path.read_bytes()
        if live:
            require(b"\x00" not in data and b"<!DOCTYPE" not in data, "Invalid live result XML")
            data.decode("utf-8")
        root = ET.fromstring(data)
        times = root.find("{*}Times")
        require(times is not None, "Missing TRX timestamps")
        start, finish = utc(times.get("start", "")), utc(times.get("finish", ""))
        require(since <= start <= finish <= now, "Stale or inconsistent TRX timestamps")
        summary = root.find("{*}ResultSummary")
        require(summary is not None and summary.get("outcome") == "Completed", "Incomplete test run")
        counters = summary.find("{*}Counters")
        definitions = root.findall(".//{*}UnitTest")
        names = {unit.get("storage", "").replace("\\", "/").split("/")[-1].lower() for unit in definitions}
        require(len(names) == 1, "Each TRX must contain exactly one test assembly")
        name = names.pop()
        require(name in expected and name not in seen, "Unknown or duplicate test assembly")
        ids = {unit.get("id") for unit in definitions}
        require(len(ids) == len(definitions) and None not in ids and "" not in ids, "Ambiguous TRX definition")
        for unit in definitions:
            methods = unit.findall("{*}TestMethod")
            require(len(methods) == 1 and methods[0].get("className") and methods[0].get("name"),
                    "Missing or ambiguous test method")
            if live:
                require(methods[0].get("className").lower().startswith(name.removesuffix(".dll") + "."),
                        "Test class outside its expected assembly")
        rows = root.findall(".//{*}UnitTestResult")
        require(rows and counters is not None and {row.get("testId") for row in rows} == ids,
                "Missing test result or definition")
        require(all(int(counters.get(k, -1)) == len(rows) for k in ("passed", "executed", "total"))
                and all(int(counters.get(k, -1)) == 0 for k in ("failed", "notExecuted", "error", "aborted", "timeout")),
                "Incomplete TRX counters")
        for row in rows:
            key = row.get("executionId")
            require(start <= utc(row.get("startTime", "")) <= utc(row.get("endTime", "")) <= finish,
                    "Test result outside the recorded run")
            require(row.get("outcome") == "Passed" and key and key not in executions,
                    "Failed, skipped or duplicate test execution")
            executions.add(key)
        seen[name] = {"passed": len(rows), "sha256": hashlib.sha256(data).hexdigest()}
    require(expected == seen.keys(), "Missing test assemblies: " + ", ".join(sorted(expected - seen.keys())))
    return dict(sorted(seen.items()))


def execution_counts(directory, inventory):
    # The adapter can emit multiple theory rows under one testId. Retain
    # multiplicity without using display names that contain generated inputs.
    by_hash = {row["sha256"]: name for name, row in inventory.items()}
    counts = Counter()
    for path in directory.glob("*.trx"):
        data = path.read_bytes()
        name = by_hash.pop(hashlib.sha256(data).hexdigest(), None)
        require(name, "Test results changed after validation")
        counts.update((name, row.attrib["testId"]) for row in ET.fromstring(data).findall(".//{*}UnitTestResult"))
    require(not by_hash, "Validated test results missing")
    return counts


def integration_count(output, components, full):
    baseline = execution_counts(output / "components", components)
    combined = execution_counts(output / "full", full)
    require(baseline <= combined, "Full suite omitted component cases")
    return combined.total() - baseline.total()
