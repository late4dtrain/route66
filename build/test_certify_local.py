import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import certify_local
import local_services as services


class LocalCertificationTests(unittest.TestCase):
    def test_ambient_endpoints_and_identity_settings_are_discarded(self):
        keys = ("AZURE_CLIENT_ID", "ARM_USE_OIDC", "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "DOCKER_HOST",
                "DOCKER_CONTEXT", "HTTP_PROXY", "ROUTE66_MONGODB_CONNECTION_STRING", services.BUS)
        with patch.dict(os.environ, {key: "discard" for key in keys}):
            self.assertFalse(services.clean_env().keys() & set(keys))

    def test_nonlocal_or_ambiguous_simulator_profile_fails_before_network_access(self):
        with patch("socket.getaddrinfo") as resolve, patch("socket.create_connection") as connect:
            for host in ("other", "localhost.example", "localhost@other", "localhost:5671", "localhost;Endpoint=x"):
                with self.subTest(host=host), self.assertRaises(ValueError):
                    services.simulator(f"Endpoint=sb://{host}/;SharedAccessKeyName=user;SharedAccessKey=x")
            resolve.assert_not_called()
            resolve.return_value = [(2, 1, 6, "", ("192.0.2.1", 443))]
            with self.assertRaises(ValueError):
                services.simulator("Endpoint=sb://localhost/;SharedAccessKeyName=user;SharedAccessKey=x")
            connect.assert_not_called()

    def test_declines_a_remote_docker_engine_and_missing_licence_acceptance(self):
        s = services.Services("run", {}, {})
        with patch.object(s, "docker", side_effect=["other", "tcp://example.invalid:1234"]) as docker:
            with self.assertRaises(ValueError):
                with s.running("", False):
                    self.fail("accepted licence implicitly")
            docker.assert_not_called()
            with self.assertRaises(ValueError):
                s.check_engine()

    def test_partial_startup_only_cleans_up_this_runs_label(self):
        s = services.Services("run", {}, {})
        calls = []
        created = "e" * 64

        def docker(*args):
            calls.append(args)
            if args[0] == "ps":
                self.assertEqual(args[-1], "label=route66.certification=run")
                return created if len(calls) == 1 else ""

        with patch.object(s, "check_engine"), patch.object(s, "docker", side_effect=docker), \
                patch.object(services, "simulator"), patch.object(s, "provision", side_effect=RuntimeError):
            with self.assertRaises(RuntimeError):
                with s.running("", True):
                    self.fail("incomplete launch")
        self.assertEqual([("rm", "--force", "--volumes", created)], [args for args in calls if args[0] == "rm"])
        self.assertEqual({"removed": 1, "remaining": 0}, s.report["cleanup"])

    def test_cleanup_failure_prevents_a_successful_decision(self):
        s = services.Services("run", {}, {})
        with patch.object(s, "docker", return_value="leftovers"), self.assertRaises(RuntimeError):
            s.cleanup()

    def test_cleanup_attempts_other_services_when_docker_cannot_start(self):
        s = services.Services("run", {}, {})
        first, second = "a" * 64, "b" * 64
        with patch.object(s, "docker", side_effect=[first + "\n" + second, OSError(), "", first]) as docker:
            with self.assertRaisesRegex(RuntimeError, "Container cleanup incomplete"):
                s.cleanup()
        self.assertEqual(("rm", "--force", "--volumes", second), docker.call_args_list[2].args)
        self.assertEqual({"removed": 1, "remaining": 1}, s.report["cleanup"])

    def test_waits_for_amqp_before_running_erlang_tools_on_a_new_volume(self):
        s = services.Services("run", {}, {})
        with patch("socket.create_connection") as connect, patch.object(s, "execute", return_value=True) as diagnostic:
            client = connect.return_value.__enter__.return_value
            client.recv.side_effect = [b"", b"\x01"]
            self.assertFalse(s.rabbit_ready(1234))
            diagnostic.assert_not_called()
            self.assertTrue(s.rabbit_ready(1234))
            diagnostic.assert_called_once()

    def test_broker_hold_is_measured_and_always_ends_after_an_interruption(self):
        s = services.Services("run", {}, {})
        s.created["rabbit"] = "broker"
        with patch.object(s, "docker") as docker, patch("local_services.time.sleep") as sleep, \
                patch("local_services.time.monotonic", side_effect=[1, 4.125, 5]):
            self.assertEqual(3125, s.interrupt())
            sleep.assert_called_once_with(3)
            sleep.side_effect = KeyboardInterrupt
            with self.assertRaises(KeyboardInterrupt):
                s.interrupt()
            self.assertEqual([("pause", "broker"), ("unpause", "broker")] * 2,
                             [call.args for call in docker.call_args_list])

    def test_extended_profile_requires_explicit_capacity_and_no_missed_latency_gates(self):
        for conditions in ({"capacity": "unverified"}, {"profile": "validation"}, {"capacity": "inconclusive"},
                           {"tunedP99MissesMs": {"interrupt": 3000}}):
            with self.subTest(conditions=conditions), tempfile.TemporaryDirectory() as root, \
                    patch.object(certify_local, "ARTIFACTS", Path(root)), patch("builtins.print"):
                output = Path(root) / "run"
                output.mkdir()
                state = {"run": "run", "steps": {}, "profile": "extended"}
                result = {"status": "passed", "profile": "extended", "capacity": "passed",
                          "tunedP99MissesMs": {}, **conditions}
                with self.assertRaises(RuntimeError):
                    certify_local.drill(state, output, "performance", lambda _: result)
                self.assertNotEqual("passed", state.get("capacity"))

    def test_incomplete_drills_are_never_accepted(self):
        with tempfile.TemporaryDirectory() as root, patch.object(certify_local, "ARTIFACTS", Path(root)):
            output = Path(root) / "run"
            output.mkdir()
            state = {"run": "run", "steps": {}}
            with patch("builtins.print"), self.assertRaises(RuntimeError):
                certify_local.drill(state, output, "test", lambda _: {"status": "inconclusive"})
            self.assertEqual("incomplete", state["steps"]["test"]["status"])

    def test_component_inventory_is_separate_from_stage_timing_metadata(self):
        inventory = {"one.tests.dll": {"passed": 1, "sha256": "hash"}}
        state = {"run": "run", "steps": {}}
        with (tempfile.TemporaryDirectory() as root, patch.object(certify_local, "ARTIFACTS", Path(root)),
              patch.object(certify_local, "invoke", return_value="Ran 1 test"),
              patch.object(certify_local, "dependency_graph", return_value="graph"),
              patch.object(certify_local, "test_suite", return_value=inventory.copy()), patch("builtins.print")):
            output = Path(root) / "run"
            output.mkdir()
            self.assertEqual(inventory, certify_local.build_and_test({}, output, state))
        self.assertEqual("passed", state["steps"]["components"]["status"])
