import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

with patch.object(sys, "path", [str(Path(__file__).resolve().parents[1] / "perf"), *sys.path]):
    import certify


class PerformanceCertificationTests(unittest.TestCase):
    def setUp(self):
        self.row = {"effectsPerSecond": 100, "cpuMsPerEffect": 10,
                    "latencyMs": {"effect": {"p99": 10}, "settlement": {"p99": 12}}}
        self.groups = {"baseline": [self.row] * 3, "disabled": [self.row] * 3,
                       "tuned": [dict(self.row, cpuMsPerEffect=9)] * 3}

    def test_rate_step_requires_settlement_and_all_three_runs(self):
        self.assertEqual(100, certify.sustainable({100: self.groups, 150: self.groups}, "tuned"))
        self.row["latencyMs"]["settlement"]["p99"] = 2100
        self.assertEqual(0, certify.sustainable({100: self.groups}, "disabled"))
        self.row["latencyMs"]["settlement"]["p99"] = float("nan")
        with self.assertRaises(certify.EvidenceError):
            certify.sustainable({100: self.groups}, "disabled")
        self.groups["disabled"].pop()
        with self.assertRaises(certify.EvidenceError):
            certify.sustainable({100: self.groups}, "disabled")

    def test_recovered_interruption_cannot_hide_a_tuned_latency_miss(self):
        cases = {
            "baseline": {"args": [], "latencyMs": {"effect": {"p99": 2400}}},
            "soak": {"args": ["--pool", "4"], "latencyMs": {"effect": {"p99": 2000}}},
            "interrupted": {"status": "passed", "drainSeconds": 2.4, "args": ["--pool", "4"],
                            "latencyMs": {"effect": {"p99": 3144}}},
        }
        self.assertEqual({"interrupted": 3144}, certify.tuned_misses(cases))
        cases["soak"]["latencyMs"]["effect"]["p99"] = None
        with self.assertRaises(certify.EvidenceError):
            certify.tuned_misses(cases)

    def test_certification_requires_a_measured_three_second_broker_hold(self):
        certify.verify_interruption({"callbackMs": 3200, "pausedMs": 3000})
        for sample in ({}, {"callbackMs": 3400}, {"callbackMs": 3400, "pausedMs": 2999},
                       {"callbackMs": 2000, "pausedMs": 3000}, {"callbackMs": 3300, "pausedMs": float("nan")}):
            with self.subTest(sample=sample), self.assertRaises(certify.EvidenceError):
                certify.verify_interruption(sample)

    def test_later_failure_retains_already_observed_tuned_miss(self):
        def build(workspace, env, result):
            result["builds"] = {"candidate": {"revision": "1234567"}}
            return {"candidate": "driver"}

        def workloads(trial, *args):
            trial("interrupted", "candidate", certify.TUNED)

        with (tempfile.TemporaryDirectory() as directory,
              patch.object(certify, "environment", return_value={}),
              patch.object(certify, "build_drivers", build),
              patch.object(certify, "workloads", workloads),
              patch.object(certify, "execute", return_value=({"latencyMs": {"effect": {"p99": 3144}}}, None)),
              patch.object(certify, "reconcile", return_value={}),
              patch.object(certify, "bounds", side_effect=certify.EvidenceError("Missing shutdown evidence"))):
            result = certify.run(Path(directory), {})
            self.assertEqual("failed", result["status"])
            self.assertEqual({"interrupted": 3144}, result["tunedP99MissesMs"])

    def test_identical_binary_control_and_missing_readings(self):
        self.assertFalse(certify.decision(self.groups, [self.row] * 3)["noisy"])
        controls = [self.row, self.row, dict(self.row, effectsPerSecond=110)]
        result = certify.decision(self.groups, controls)
        self.assertTrue(result["noisy"])
        self.assertTrue(result["cpuImproved"])
        self.assertTrue(certify.decision(self.groups, [controls[-1]] * 3)["noisy"])
        for invalid in (None, float("nan"), 0, True):
            with self.subTest(invalid=invalid), self.assertRaises(certify.EvidenceError):
                certify.decision(self.groups, [dict(self.row, cpuMsPerEffect=invalid)] * 3)

    def test_soak_requires_coverage_and_distinguishes_diagnostics(self):
        sample = {"heapChecks": [{"RetainedBytes": 100, "Collection": 3},
                                 {"RetainedBytes": 104, "Collection": 4}]}
        resources = {role + ".resources.json": sample for role in ("producer-1", "consumer-0-2")}
        window = {"initial": 100, "final": 110, "initialSamples": 810, "finalSamples": 810,
                  "fullCollectionsInBothWindows": True}
        windows = {"producer-1": window, "consumer-0-2": window}
        for changes, decision in (({}, "passed"), ({"initialSamples": 809}, "unverified"),
                                  ({"fullCollectionsInBothWindows": False}, "unverified"),
                                  ({"final": 111}, "failed")):
            with self.subTest(changes=changes), patch.dict(window, changes):
                result = certify.memory(resources, windows, True)
                self.assertEqual(decision, result["producer-1"]["decision"])
        self.assertEqual("unverified", certify.memory(resources, None, False)["producer-1"]["decision"])
        with self.assertRaises(certify.EvidenceError):
            certify.memory(resources, {"producer-1": window}, True)

    def test_no_reuse_or_ambient_provider_access(self):
        self.assertEqual({"PATH": "tools"}, certify.environment(
            {"PATH": "tools", "AZURE_PROFILE": "unused", "ROUTE66_OTHER": "unused"}))
        with tempfile.TemporaryDirectory() as directory:
            result = certify.run(Path(directory), {})
            self.assertEqual("failed", result["status"])
            self.assertEqual("unverified", result["capacity"])
            with self.assertRaises(certify.EvidenceError):
                certify.run(Path(directory), {})

    def test_validation_never_runs_long_trials_and_exercises_cleanup_matrix(self):
        trials = {}
        certify.workloads(lambda name, driver, args, **kwargs: trials.update({name: (driver, args)}),
                          {}, False, lambda: None, None)
        self.assertTrue(set(certify.REFERENCES) <= set(trials))
        self.assertEqual({f"cleanup-{store}-{receipt}" for store in ("sqlserver", "postgresql", "mongodb")
                          for receipt in ("inbox", "outbox")}, {name for name in trials if name.startswith("cleanup-")})
        self.assertIn("overload-interrupt", trials)
        self.assertFalse(any("7200" in args for _, args in trials.values()))

    def test_extended_profile_uses_rotating_runs_before_sequential_two_hour_soaks(self):
        trials = []

        def execute(label, driver, args, **kwargs):
            trials.append((label, driver, args))
            return self.row

        result = {}
        certify.workloads(execute, result, True, lambda: None, None)
        self.assertEqual({"phase5-phase6", "phase5-candidate", "phase6-candidate"}, set(result["comparisons"]))
        self.assertEqual(["baseline", "disabled", "tuned", "control", "disabled", "tuned", "baseline", "control",
                          "tuned", "baseline", "disabled", "control"],
                         [name.split("-")[-1] for name, _, _ in trials[:12]])
        soaks = [(driver, args) for name, driver, args in trials if name.endswith("-soak")]
        self.assertEqual(list(certify.REFERENCES), [driver for driver, _ in soaks])
        for _, args in soaks:
            for flag in ("7200", "--heap-check", "1500"):
                self.assertIn(flag, args)

    def test_no_capacity_claim_when_both_reference_and_disabled_miss_the_first_rate(self):
        def execute(label, driver, args, **kwargs):
            if "--pool" in args:
                return dict(self.row, cpuMsPerEffect=8, effectsPerSecond=150)
            return dict(self.row, effectsPerSecond=90)

        result = {}
        certify.comparisons(execute, result)
        for comparison in result["comparisons"].values():
            self.assertEqual({"baseline": 0, "disabled": 0, "tuned": 150}, comparison["stableThrough"])
            self.assertEqual("inconclusive", comparison["decision"])

    def test_capacity_gain_must_exceed_the_uncertainty_between_tested_rates(self):
        for tuned_rate, decision in ((150, "inconclusive"), (225, "passed")):
            def execute(label, driver, args, **kwargs):
                return dict(self.row, effectsPerSecond=tuned_rate if "--pool" in args else 100)

            result = {}
            certify.comparisons(execute, result)
            for comparison in result["comparisons"].values():
                self.assertEqual(decision, comparison["decision"])
                self.assertEqual(decision == "passed", comparison["throughputImproved"])

    def test_missing_identity_timestamps_or_settlement_fails_even_for_a_green_summary(self):
        data = {"plan": {"Count": 1, "Warmup": 0, "Subscribers": 1, "Producer": "producer",
                         "Ordered": False, "TwoEffects": False, "Direct": False},
                "passed": True, "errors": [], "outcomes": {"Confirmed": 1}, "distinct": 1, "expected": 1,
                "missingConfirmed": 0, "unsettled": 0, "rejected": 0, "failedSettlements": 0,
                "skippedSamples": 0, "duplicates": 0, "sequenceGaps": 0, "machine": {"Frequency": 1000},
                "latencyMs": {"effect": {"p99": 3000, "count": 1}, "settlement": {"p99": 3002, "count": 1},
                              "sendToAcknowledgement": {"p99": 901, "count": 1}}}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            identifier = path.name + "-0"
            row = {"id": identifier, "subscriber": 0, "outcome": "Confirmed", "First": 3100, "Second": 0,
                   "Intended": 100, "Offered": 105, "Started": 2200, "Acknowledged": 3101, "Ended": 3103,
                   "Settled": 3102, "Duplicates": 0, "FailedSettlements": 0, "Rejected": 0}
            (path / "manifest.jsonl").write_text(json.dumps({"id": identifier, "producer": "producer",
                "subscribers": 1, "effectsPerSubscriber": 1, "warmup": False, "dueTicks": 0}), encoding="utf-8")
            (path / "deliveries.jsonl").write_text(json.dumps(row), encoding="utf-8")
            result = certify.reconcile(data, path)
            self.assertEqual((1, 0, 1), (result["lateEffects"], result["lateAtOffer"], result["lateAtSendStart"]))
            self.assertEqual({"index": 0, "effect": 3000, "offerDelay": 5, "publisherQueue": 2095,
                              "sendToAcknowledgement": 901, "effectMinusAcknowledgement": -1,
                              "settlementMinusEffect": 2}, result["slowestEffectMs"])
            for changes in ({"p99": 1999}, {"count": 0}):
                with patch.dict(data["latencyMs"]["effect"], changes), self.assertRaises(certify.EvidenceError):
                    certify.reconcile(data, path)
            for change in ({"id": "other"}, {"Settled": 0}, {"FailedSettlements": 1}, {"Duplicates": 2},
                           {"Offered": 0}, {"Started": 99}, {"Acknowledged": 0}, {"Acknowledged": 3200}):
                with self.subTest(change=change), self.assertRaises(certify.EvidenceError):
                    (path / "deliveries.jsonl").write_text(json.dumps(dict(row, **change)), encoding="utf-8")
                    certify.reconcile(data, path)

    def test_shutdown_requires_both_processes_and_every_rental_and_channel_returned(self):
        plan = {"Direct": False, "Replicas": 1, "Pool": 4, "Inflight": 0}
        resources = {"producer-1.resources.json": {}, "consumer-0-2.resources.json": {}}
        counters = {"route66.rabbitmq.channels.created": {"Sum": 3},
                    "route66.rabbitmq.channels.discarded": {"Sum": 3},
                    "route66.rabbitmq.channels.in_use": {"Samples": 2, "Maximum": 1, "Sum": 0}}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            for key in ("producer-1", "consumer-0-2"):
                (path / (key + ".jsonl")).write_text('{"activeCallbacks":0}', encoding="utf-8")
                (path / (key + ".metrics.json")).write_text(json.dumps(counters), encoding="utf-8")
            self.assertEqual({"Pool": 1}, certify.bounds(path, {"plan": plan, "resources": resources}))
            for missing in resources:
                with self.assertRaises(certify.EvidenceError):
                    certify.bounds(path, {"plan": plan, "resources": {missing: {}}})
            for key, changes in (("discarded", {"Sum": 2}), ("in_use", {"Sum": 1}), ("in_use", {"Maximum": 5})):
                with patch.dict(counters["route66.rabbitmq.channels." + key], changes):
                    (path / "producer-1.metrics.json").write_text(json.dumps(counters), encoding="utf-8")
                    with self.assertRaises(certify.EvidenceError):
                        certify.bounds(path, {"plan": plan, "resources": resources})

    def test_one_consumer_has_separate_provisioning_and_receiving_connections(self):
        plan = {"Subscribers": 1, "Replicas": 1, "Pool": 4, "Publishers": 8}
        sample = {"connections": 3, "channels": 5}
        stopped = {"connections": 0, "channels": 0}
        self.assertEqual(sample, certify.broker_bounds(plan, [sample], stopped))
        for key in sample:
            with self.subTest(key=key), self.assertRaises(certify.EvidenceError):
                certify.broker_bounds(plan, [{**sample, key: sample[key] + 1}], stopped)
            with self.subTest(key=key), self.assertRaises(certify.EvidenceError):
                certify.broker_bounds(plan, [sample], {**stopped, key: 1})
        self.assertEqual(9, certify.broker_bounds(dict(plan, Pool=0), [dict(sample, channels=9)], stopped)["channels"])
