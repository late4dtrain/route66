import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import local_monitor as monitor


class LocalMonitorTests(unittest.TestCase):
    def observations(self, **overrides):
        counters = dict(detectionMs=72_000, faultScrapedMs=42_000, dashboardFaultMs=42_100,
                        ruleActiveAtMs=59_000, rulePendingMs=59_120, firingEvaluationMs=119_000,
                        ruleFiringMs=119_230, notificationMs=119_150, firingMs=120_000,
                        recoveryMs=5000, clearScrapedMs=15_000, dashboardClearMs=15_250,
                        ruleInactiveMs=150_100, resolutionMs=150_200, clearedMs=151_000)
        return dict(counters, **overrides)

    def test_monitor_requires_a_local_engine_and_an_empty_output(self):
        with patch.object(monitor, "_invoke", return_value="ssh://example.invalid"):
            with self.assertRaises(ValueError):
                monitor._check_engine({"DOCKER_CONTEXT": "remote"})
            with self.assertRaises(ValueError):
                monitor._check_engine({"DOCKER_HOST": "tcp://example.invalid:2376"})
        for socket in ("npipe:////./pipe/dockerDesktopLinuxEngine", "unix:///var/run/docker.sock"):
            monitor._check_engine({"DOCKER_HOST": socket})
        with tempfile.TemporaryDirectory() as temp, patch.object(monitor, "_invoke") as commands:
            output = Path(temp)
            (output / "monitoring.json").touch()
            with self.assertRaises(ValueError):
                monitor.run(output, output, {})
            commands.assert_not_called()

    def test_publish_rejects_inherited_or_duplicate_package_sources_before_build(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(monitor, "_invoke") as commands:
            root = Path(temp)
            (root / "feed").mkdir()
            for prefix in ("", '<clear/><add key="local" value="https://example.invalid"/>'):
                (root / "NuGet.Config").write_text(
                    f'<configuration><packageSources>{prefix}<add key="local" value="{root / "feed"}"/>'
                    f'<add key="thirdparty" value="{root}"/></packageSources></configuration>', encoding="utf-8")
                with self.assertRaisesRegex(RuntimeError, "package sources"):
                    monitor._publish(root, root, {})
            commands.assert_not_called()

    def test_only_the_quick_profile_shortens_holds_and_all_expressions_match(self):
        original = (monitor.GUIDE / "alerts.yml").read_bytes()
        expressions = [line for line in original.splitlines() if b"expr:" in line]
        self.assertTrue(expressions)
        for extended in (True, False):
            with self.subTest(extended=extended), tempfile.TemporaryDirectory() as temp:
                work = Path(temp)
                hashes = monitor._configure(work, extended)
                rules = (work / "prometheus/alerts.yml").read_bytes()
                self.assertEqual(extended, hashes["sourceRules"] == hashes["loadedRules"])
                self.assertEqual(expressions, [line for line in rules.splitlines() if b"expr:" in line])
                other, receive = rules.split(b"  - name: route66-receive")
                self.assertIn(b"interval: 30s" if extended else b"interval: 1s", other)
                self.assertIn(b"interval: 10s" if extended else b"interval: 1s", receive)
                self.assertEqual(1, receive.count(b"- alert:"))
                self.assertIn(b"- alert: Route66PersistentReceiveFailure", receive)
                self.assertIn(b"for: 1m" if extended else b"for: 3s", receive)
                self.assertIn(b"keep_firing_for: 2m" if extended else b"keep_firing_for: 4s", receive)
                self.assertIn(b"keep_firing_for: 2m" if extended else b"keep_firing_for: 4s", rules)
                model = json.loads((work / "grafana/panels/dashboard.json").read_text(encoding="utf-8"))
                self.assertEqual("route66-operations", model["uid"])
                self.assertTrue(all(p["datasource"]["uid"] == "local" for p in model["panels"]))

    def test_failed_and_late_observations_are_never_certified_or_forwarded(self):
        counters = self.observations(detectionMs=74_000, firingMs=149_000)
        raw = json.dumps(dict(status="passed", timings=dict(counters, extra="private")))
        self.assertEqual(counters, monitor._evidence(raw, True))
        for invalid in (dict(clearedMs=True), dict(detectionMs=74_001), dict(firingMs=149_001),
                        dict(firingMs=1), dict(recoveryMs=0), dict(clearedMs=4000),
                        dict(notificationMs=120_001), dict(rulePendingMs=119_500),
                        dict(dashboardClearMs=151_001), dict(resolutionMs="private")):
            with self.subTest(invalid=invalid), self.assertRaises(RuntimeError) as failure:
                monitor._evidence(json.dumps(dict(status="passed", timings=self.observations(**invalid))), True)
            self.assertNotIn("private", str(failure.exception))
        for field in monitor.MEASUREMENTS:
            incomplete = self.observations()
            del incomplete[field]
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                monitor._evidence(json.dumps(dict(status="passed", timings=incomplete)), False)

    def test_timeout_retains_only_observed_stages_and_sanitizes_host_output(self):
        for stage in ("firing", "clearing", "private"):
            with self.subTest(stage=stage), tempfile.TemporaryDirectory() as case:
                failure = Path(case) / "timing-failure.json"
                partial = dict(detectionMs=61_000, rulePendingMs=89_000, ruleActiveAtMs=59_000)
                observations = dict(partial, notificationMs=False, ruleFiringMs=-1, firingMs="private",
                                    recoveryMs=10**10, extra="private")
                raw = json.dumps(dict(status="failed", stage=stage, timings=observations))
                with self.assertRaises(RuntimeError) as error:
                    monitor._evidence(raw, False, failure)
                self.assertNotIn("private", str(error.exception))
                expected = "unknown" if stage == "private" else stage
                self.assertEqual(dict(partial, stage=expected, profile="accelerated", status="failed"),
                                 json.loads(failure.read_text(encoding="utf-8")))

    def test_timing_miss_retains_only_validated_measurements_and_still_fails(self):
        for detection, firing in ((74_001, 120_000), (65_000, 149_001)):
            with self.subTest(detection=detection), tempfile.TemporaryDirectory() as case:
                failure = Path(case) / "timing-failure.json"
                counters = self.observations(detectionMs=detection, firingMs=firing)
                with self.assertRaises(RuntimeError):
                    monitor._evidence(json.dumps(dict(timings=counters, status="passed", detail="private")), True, failure)
                self.assertEqual(dict(counters, stage="bound", status="failed", profile="default"),
                                 json.loads(failure.read_text(encoding="utf-8")))

    def test_startup_failure_cleans_only_owned_containers_including_partial_start(self):
        owned, labels, removed = [], set(), []

        def invoke(env, executable, action, *args, **kwargs):
            self.assertEqual(executable, "docker")
            if action == "run":
                labels.add(args[args.index("--label") + 1])
                network = args[args.index("--network") + 1]
                self.assertEqual(network, "none" if not owned else "container:driver")
                self.assertFalse({"-p", "--publish", "--publish-all"} & set(args))
                if not owned:
                    owned.append("driver")
                    return "driver"
                owned.append("partial")
                raise KeyboardInterrupt()
            if action == "ps":
                self.assertEqual(len(labels), 1)
                self.assertIn("label=" + next(iter(labels)), args)
                return "\n".join(owned)
            self.assertEqual(action, "rm")
            removed.append(args[-1])
            owned.remove(args[-1])

        with patch.object(monitor, "_invoke", side_effect=invoke), self.assertRaises(KeyboardInterrupt):
            monitor._exercise(Path("private"), {}, dict.fromkeys(monitor.IMAGES, "image"), False)
        self.assertCountEqual(["driver", "partial"], removed)
        self.assertFalse(owned)

    def test_cleanup_continues_after_docker_errors_and_rechecks_the_run_label(self):
        owned, attempted, labels = [], [], []

        def invoke(env, executable, action, *args, **kwargs):
            if action == "run":
                owned.append(str(len(owned)))
                return owned[-1]
            if action == "wait":
                raise RuntimeError("exercise failed")
            if action == "ps":
                labels.append(args[-1])
                return "\n".join(owned)
            self.assertEqual("rm", action)
            attempted.append(args[-1])
            if len(attempted) == 1:
                raise subprocess.TimeoutExpired("docker", 90)
            if len(attempted) == 2:
                raise OSError()
            owned.remove(args[-1])

        with patch.object(monitor, "_invoke", side_effect=invoke), self.assertRaisesRegex(
                RuntimeError, "Local monitoring containers still exist"):
            monitor._exercise(Path("private"), {}, dict.fromkeys(monitor.IMAGES, "image"), False)
        self.assertEqual(["0", "1", "2"], attempted)
        self.assertEqual(["0", "1"], owned)
        self.assertEqual(2, len(labels))
        self.assertEqual(labels[0], labels[1])
        self.assertTrue(labels[0].startswith("label=route66.monitor="))
