import secrets
import tempfile
import unittest
from contextlib import nullcontext
from pathlib import Path
from unittest.mock import patch

import certification_drills as drills


class PackedDrillTests(unittest.TestCase):
    def test_restore_rejects_remote_or_inherited_package_sources_before_build(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(drills.subprocess, "run") as run:
            root = Path(tmp)
            feed = root / "feed"
            feed.mkdir()
            config = root / "NuGet.Config"
            for clear, cache in (("", root), ("<clear/>", "https://example.invalid/index.json"),
                                 ("<clear/>", "%REMOTE_SOURCE%")):
                config.write_text(f'<configuration><packageSources>{clear}'
                                  f'<add key="local" value="{feed}"/><add key="thirdparty" value="{cache}"/>'
                                  '</packageSources></configuration>', encoding="utf-8")
                with self.assertRaisesRegex(drills.DrillError, "package sources"):
                    drills.build_workers(root, root, {})
            run.assert_not_called()

    def test_rejects_nonlocal_or_ambiguous_settings_before_build_or_worker_start(self):
        secret = secrets.token_hex(12)
        rabbit = "ROUTE66_RABBITMQ_CONNECTION_STRING"
        postgres = "ROUTE66_POSTGRESQL_CONNECTION_STRING"
        host = "127.0.0.1"
        targets = {rabbit: f"amqp://user:{secret}@{host}:12345/",
                   postgres: f"Host={host};Port=23456;Username=user;Password={secret};Database=orders"}
        drills.validate_targets(targets)
        with tempfile.TemporaryDirectory() as tmp, patch.object(drills, "build_workers") as build:
            for key, bad in (
                (rabbit, targets[rabbit].replace(host, "example.invalid")),
                (rabbit, targets[rabbit] + "?host=example.invalid"),
                (rabbit, targets[rabbit].replace(":12345", ":70000")),
                (postgres, targets[postgres].replace(host, host + ",remote")),
                (postgres, targets[postgres] + ";Host=other"),
                (postgres, targets[postgres].replace("23456", "0")),
                (postgres.lower(), targets[postgres]),
            ):
                with self.assertRaises(drills.DrillError) as error:
                    drills.run(Path(tmp), Path(tmp), dict(targets, **{key: bad}))
                self.assertNotIn(secret, str(error.exception))
            build.assert_not_called()

    def test_unexpected_process_death_or_output_cannot_count_as_an_injected_failure(self):
        self.assertIsNone(drills.Drill.result("consume", 82, b"", 82))
        for code in (0, 1, 81, 83):
            with self.assertRaises(drills.DrillError):
                drills.Drill.result("consume", code, b"{}", 82)
        with self.assertRaises(drills.DrillError) as error:
            drills.Drill.result("inspect", 0, b"private response")
        self.assertNotIn("private", str(error.exception))

    def test_missing_or_extra_effects_and_a_stale_checkpoint_do_not_reconcile(self):
        expected = [{"endpoint": name, "message": "synthetic"} for name in drills.ENDPOINTS]
        messages = ["synthetic"]
        observation = dict(orders=messages, rows=1, complete=1, pending=0, leases=0, effects=expected)
        drills.reconcile(observation, messages, expected)
        for change in ({"orders": []}, {"orders": ["other"]}, {"rows": 2}, {"complete": 0},
                       {"leases": 1}, {"pending": 1}, {"effects": expected[:1]},
                       {"effects": expected + expected[:1]}, {"effects": [{"endpoint": "other"}, expected[1]]}):
            with self.subTest(change=change), self.assertRaises(drills.DrillError):
                drills.reconcile(dict(observation, **change), messages, expected)

    def test_effect_count_alone_cannot_prove_a_redelivery_was_skipped(self):
        replay = dict(acknowledgements=2, rejections=0, skipped=1)
        drills.Drill.confirm(replay, copies=2, skipped=1)
        for change in ({"acknowledgements": 1}, {"rejections": 1}, {"skipped": 0}):
            with self.assertRaises(drills.DrillError):
                drills.Drill.confirm(dict(replay, **change), copies=2, skipped=1)

    def test_cutover_rejects_the_right_wire_name_with_a_missing_v2_field(self):
        for case, writer in (("upgrade", drills.OLD), ("new-contract", drills.NEW)):
            with self.subTest(case=case), tempfile.TemporaryDirectory() as tmp:
                drill = drills.Drill({}, Path(tmp), {})
                identity = "A" * 64
                snapshot = dict(orders=[identity], rows=1, complete=1, pending=0, leases=0,
                                depths=dict(board=0, mail=0, audit=0), published=[])
                with (patch.object(drill, "call", return_value={"message": identity}),
                      patch.object(drill, "consume"), patch.object(drill, "inspect"),
                      patch.object(drill, "installed_reader", side_effect=lambda _: nullcontext())):
                    drill.exercise(case, writer=writer, dispatcher=drills.NEW, reader=drills.NEW)
                snapshot["effects"] = [dict(row, channel=None) for row in drill.effects]
                with patch.object(drill, "call", return_value=snapshot), self.assertRaisesRegex(
                        drills.DrillError, "incorrectly handled effect"):
                    drill.inspect(wire=drills.NEW)

    def test_partial_cases_or_truncated_ledger_cannot_pass(self):
        for fault in ("missing case", "truncated ledger"):
            with self.subTest(fault=fault), tempfile.TemporaryDirectory() as tmp:
                drill = drills.Drill({}, Path(tmp), {})
                ledger = Path(tmp) / "ledger.jsonl"

                def fake_worker(action, *args, **kwargs):
                    if action == "stage":
                        return {"message": f"{args[0]:064X}"}

                def exercise(case, **kwargs):
                    if fault == "missing case" and case == "backup-rollback":
                        return
                    drills.Drill.exercise(drill, case, **kwargs)
                    if fault == "truncated ledger" and case == "backup-rollback":
                        ledger.write_bytes(ledger.read_bytes()[:-10])

                with (patch.object(drill, "call", side_effect=fake_worker),
                      patch.object(drill, "exercise", side_effect=exercise),
                      patch.object(drill, "consume"), patch.object(drill, "inspect"),
                      patch.object(drill, "installed_reader", side_effect=lambda _: nullcontext()),
                      self.assertRaisesRegex(drills.DrillError, "Incomplete")):
                    drill.execute()

    def test_expected_input_is_logged_even_when_the_writer_stops_before_returning_an_id(self):
        with tempfile.TemporaryDirectory() as tmp:
            drill = drills.Drill({}, Path(tmp), {})
            with patch.object(drill, "call", side_effect=drills.DrillError("writer stopped")):
                with self.assertRaises(drills.DrillError):
                    drill.exercise("control")
            self.assertEqual(["offered"], [item["disposition"] for item in drill.records])
            self.assertEqual(drills.ENDPOINTS, drill.records[0]["expected"])
            self.assertTrue((Path(tmp) / "ledger.jsonl").is_file())
