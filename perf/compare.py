"""Run three balanced comparisons with in-process warm-up on the same host."""

import argparse
import json
from pathlib import Path
from statistics import median
import subprocess
import uuid


def compare(groups, budget):
    def measurements(runs):
        return {
            "effectsPerSecond": median(row["effectsPerSecond"] for row in runs),
            "cpuMsPerEffect": median(row["cpuMsPerEffect"] for row in runs),
            "p99ms": median(row["latencyMs"]["effect"]["p99"] for row in runs),
        }

    data = {name: measurements(runs) for name, runs in groups.items()}
    base, disabled, tuned = (data[name] for name in ("baseline", "disabled", "tuned"))
    data["disabledWithinTolerance"] = (
        disabled["effectsPerSecond"] >= 0.95 * base["effectsPerSecond"]
        and disabled["p99ms"] <= 1.05 * base["p99ms"]
    )
    data["tunedWithinBudget"] = all(
        row["latencyMs"]["effect"]["p99"] <= budget for row in groups["tuned"]
    )
    data["observedImprovement"] = (
        tuned["effectsPerSecond"] >= 1.1 * base["effectsPerSecond"]
        or base["cpuMsPerEffect"] > 0 and tuned["cpuMsPerEffect"] <= 0.9 * base["cpuMsPerEffect"]
    )
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--baseline-revision", required=True)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--budget-ms", type=float, required=True)
    parser.add_argument("--tuning", required=True, help='Quoted switches, e.g. "--pool 4"')
    parser.add_argument("--output", type=Path, default=Path("artifacts/perf"))
    parser.add_argument("workload", nargs=argparse.REMAINDER, help="Common driver options after --")
    args = parser.parse_args()
    if args.workload[:1] != ["--"] or not 0 < args.budget_ms < float("inf"):
        parser.error("Supply a positive budget and separate common driver options with --.")
    common = args.workload[1:]
    if any(flag in common for flag in ("--output", "--revision", "--fault", "--consumer", "--warmup")):
        parser.error("Each run owns its output and revision. Use the driver directly for faults.")
    tuning = args.tuning.split()
    if not tuning or len(tuning) % 2 or any(
        key not in {"--pool", "--batch", "--batch-bytes", "--prefetch", "--inflight", "--queue-limit",
                    "--rate-limit", "--burst", "--admission-ms", "--pages"} or not value.isdecimal()
        for key, value in zip(tuning[::2], tuning[1::2])
    ):
        parser.error("Use numeric driver tuning options only.")
    root = args.output / ("comparison-" + uuid.uuid4().hex)
    root.mkdir(parents=True)
    print(root, flush=True)
    groups = {"baseline": [], "disabled": [], "tuned": []}
    names = list(groups)
    for iteration in range(1, 4):
        offset = iteration - 1
        for name in names[offset:] + names[:offset]:
            output = root / f"{iteration}-{name}"
            driver, revision = (
                (args.baseline, args.baseline_revision) if name == "baseline"
                else (args.candidate, args.revision)
            )
            command = ["dotnet", driver, "--revision", revision, "--output", output, "--warmup", "100", *common]
            if name == "tuned":
                command.extend(tuning)
            run = subprocess.run(command, check=False)
            if run.returncode:
                raise SystemExit(f"{name} failed. Check the retained summaries.")
            report, = output.glob("perf*/summary.json")
            row = json.loads(report.read_text(encoding="utf-8"))
            if not row["passed"] or row["failedSettlements"] or row["rejected"]:
                raise SystemExit("Stop on delivery failure. Inspect the retained summaries.")
            groups[name].append(row)
    results = compare(groups, args.budget_ms)
    results["budgetMs"] = args.budget_ms
    text = json.dumps(results, indent=2)
    (root / "comparison.json").write_text(text + "\n", encoding="utf-8")
    print(text)
    return 0 if all(results[k] for k in (
        "disabledWithinTolerance", "tunedWithinBudget", "observedImprovement"
    )) else 1


if __name__ == "__main__":
    raise SystemExit(main())
