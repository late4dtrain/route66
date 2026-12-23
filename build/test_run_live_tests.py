import copy
import os
import signal
import subprocess
import tempfile
import unittest
from contextlib import nullcontext
from pathlib import Path
from unittest.mock import call, patch

import azure_preflight
import live_identity
import run_live_tests as live
from container_tests import Cancelled


class LiveTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, GITHUB_RUN_ID="72", GITHUB_RUN_ATTEMPT="1",
            GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="889549186",
            GITHUB_REPOSITORY_OWNER_ID="52351969", GITHUB_EVENT_NAME="workflow_dispatch",
            GITHUB_REF="refs/heads/main", AZURE_SQL_TEST_IPV4="9.9.9.9",
            CANDIDATE_SHA="b" * 40, GITHUB_SHA="b" * 40))
        self.probe = self.enterContext(patch.object(live, "capture"))
        self.egress = self.enterContext(patch.object(live, "check_egress"))
        self.manifest = azure_preflight.synthetic(live.utc())

    def test_legacy_credentials_wrong_targets_and_swapped_or_expired_tokens_abort_before_docker(self):
        m = self.manifest
        with patch.object(live, "LiveServices") as factory:
            for bad in (dict(version=1), dict(credentials={}), dict(deployment="ci-72-2"),
                        dict(subscription="0" * 36), dict(grants={}),
                        dict(grants=m["grants"] | {"sql_setup": m["grants"]["sql_schema"]})):
                with self.assertRaises(ValueError):
                    live.run(Path("."), m | bad, True)
            for key in m["targets"]:
                with self.assertRaises(ValueError):
                    live.run(Path("."), m | {"targets": m["targets"] | {key: "localhost"}}, True)
            for field, value in (("expires", 0), ("token", m["grants"]["tables"]["token"]),
                                 ("client", m["tenant"]), ("principal", m["tenant"])):
                bad = copy.deepcopy(m)
                bad["grants"]["bus"][field] = value
                with self.assertRaises(ValueError):
                    live.run(Path("."), bad, True)
            with self.assertRaises(ValueError):
                live.run(Path("."), m, False)
            factory.assert_not_called()
            self.probe.assert_not_called()

    def test_failed_probe_on_the_test_vm_blocks_candidate_build_and_uses_only_the_schema_token(self):
        self.probe.side_effect = subprocess.CalledProcessError(1, "dotnet")
        with (patch.dict(os.environ, ARM_CLIENT_ID="forbidden", ACTIONS_ID_TOKEN_REQUEST_TOKEN="forbidden"),
              patch.object(live, "LiveServices") as factory, self.assertRaises(subprocess.CalledProcessError)):
            live.run(Path("candidate"), self.manifest, True)
        factory.assert_not_called()
        invocation = self.probe.call_args
        self.assertEqual(("dotnet", str(live.SQL_PROBE), "schema"), invocation.args)
        self.assertTrue(live.SQL_PROBE.is_absolute())
        self.assertEqual(live.SQL_PROBE.parent, invocation.kwargs["cwd"])
        self.assertEqual(195, invocation.kwargs["timeout"])
        env = invocation.kwargs["env"]
        self.assertNotIn("forbidden", env.values())
        self.assertEqual("9.9.9.9", env["ROUTE66_LIVE_SQL_EXPECTED_IPV4"])
        self.assertEqual(self.manifest["targets"]["sql_server"], env["ROUTE66_LIVE_SQL_SERVER"])
        for role, grant in self.manifest["grants"].items():
            self.assertEqual(role == "sql_schema", grant["token"] in env.values())

    def test_probe_timeout_preserves_a_margin_before_expiry(self):
        now = live.utc()
        manifest = azure_preflight.synthetic(now - 3450)
        with patch.object(live, "utc", return_value=now):
            live.probe_sql(manifest)
        self.assertEqual(60, self.probe.call_args.kwargs["timeout"])

    def test_a_tag_cannot_use_the_manual_or_another_releases_endpoints(self):
        with (patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.2.3-RC.1"),
              patch.object(live, "LiveServices") as factory):
            for release in ("manual", "v1.2.3-rc.1"):
                self.manifest["targets"] = live_identity.targets(self.manifest["subscription"], "ci-72-1", release)
                with self.assertRaises(ValueError):
                    live.run(Path("candidate"), self.manifest, True)
            self.probe.assert_not_called()
            factory.assert_not_called()

    def test_egress_drift_blocks_sql_after_the_other_two_stages(self):
        self.egress.side_effect = ValueError("address changed")
        with (patch.object(live, "LiveServices") as factory, patch.object(live, "verify_stage") as verify):
            services = factory.return_value
            services.running.side_effect = nullcontext
            with self.assertRaises(ValueError):
                live.run(Path("candidate"), self.manifest, True)
        self.assertEqual(["management", "full"], [args.args[0] for args in services.test.call_args_list])
        self.assertEqual(2, verify.call_count)
        self.egress.assert_called_once_with("AZURE_SQL_TEST_IPV4")

    def test_every_identity_boundary_uses_a_fresh_build_network_and_result_set(self):
        self.manifest["targets"] = live_identity.targets(self.manifest["subscription"], "ci-72-1", "v1.2.3-RC.1")
        with (patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.2.3-RC.1"),
              patch.object(live, "LiveServices") as factory, patch.object(live, "tls_ready", return_value=True),
              patch.object(live, "verify_stage", return_value="OK") as verify):
            services = factory.return_value
            services.running.side_effect = nullcontext
            services.provision_data_services.return_value = {"SQLSERVER": "generated"}
            services.wait.side_effect = lambda name, probe: probe()
            services.test.return_value = "start"
            self.assertEqual("OK OK OK", live.run(Path("candidate"), self.manifest, True))
            self.probe.assert_called_once()
            self.egress.assert_called_once_with("AZURE_SQL_TEST_IPV4")
            self.assertEqual([call(s) for s in live.STAGES], factory.call_args_list)
            self.assertEqual([{}, {"SQLSERVER": "generated"}, {}], [c.args[2] for c in services.test.call_args_list])
            self.assertEqual(3, services.build.call_count)
            self.assertEqual(3, len({c.args[1] for c in verify.call_args_list}))
            self.assertTrue(all(not c.args[1].exists() for c in verify.call_args_list))

    def test_candidate_gets_only_stage_specific_data_tokens_on_test_exec(self):
        for stage, roles in live.STAGES.items():
            services = live.LiveServices(stage)
            services.created["sdk"] = "a" * 64
            with patch.object(services, "docker") as docker:
                services.test(stage, self.manifest, {"SQLSERVER": "local"} if stage == "full" else {})
            invocation = docker.call_args
            self.assertNotIn("preflight-marker", str(invocation.args))
            self.assertNotIn("--mount", invocation.args)
            self.assertFalse(invocation.kwargs["capture"])
            self.assertEqual(stage != "full", "--filter" in invocation.args)
            variables = invocation.kwargs["variables"]
            self.assertNotIn("ROUTE66_LIVE_SQL_EXPECTED_IPV4", variables)
            self.assertEqual(stage == "full", "ROUTE66_SQLSERVER_CONNECTION_STRING" in variables)
            for name, grant in self.manifest["grants"].items():
                self.assertEqual(name in roles, grant["token"] in variables.values())
            self.assertEqual({k for k in variables if not k.startswith("ROUTE66_")}, set())

    def test_cleanup_on_timeout_only_removes_the_created_network_after_containers(self):
        services = live.LiveServices("full")
        network = "b" * 64
        with (patch.object(services, "check_engine"), patch.object(services, "pull"),
              patch.object(services, "docker", side_effect=[network, "", "", network, "", ""]) as docker,
              self.assertRaises(subprocess.TimeoutExpired)):
            with services.running():
                raise subprocess.TimeoutExpired("docker", 1)
        self.assertEqual(["network", "ps", "ps", "network", "network", "network"], [c.args[0] for c in docker.call_args_list])
        self.assertEqual("label=" + services.label, docker.call_args_list[-1].args[-1])
        self.assertEqual(call("network", "rm", network), docker.call_args_list[-2])

    def test_termination_during_a_probe_interrupts_retries_and_cleans_up(self):
        services = live.LiveServices("full")
        previous = signal.getsignal(signal.SIGTERM)
        network, cid = "b" * 64, "c" * 64
        with (patch.object(services, "check_engine"), patch.object(services, "pull"),
              patch.object(services, "docker", side_effect=[network, cid, "", "", network, "", ""]) as docker,
              self.assertRaises(Cancelled)):
            with services.running():
                services.wait("service", lambda: signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None))
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))
        self.assertIn(call("rm", "--force", "--volumes", cid), docker.call_args_list)
        self.assertEqual(call("network", "rm", network), docker.call_args_list[-2])

    def test_interrupted_network_creation_reconciles_the_label_and_restores_signal_handling(self):
        services = live.LiveServices("full")
        previous = signal.getsignal(signal.SIGTERM)
        network = "d" * 64
        with (patch.object(services, "check_engine"), patch.object(services, "pull"),
              patch.object(services, "docker", side_effect=[RuntimeError(), "", "", network, "", ""]) as docker,
              self.assertRaises(RuntimeError)):
            with services.running():
                self.fail("network creation failed")
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))
        self.assertEqual(call("network", "rm", network), docker.call_args_list[-2])

    def test_trusted_verifier_requires_a_successful_exit_and_only_aggregate_output(self):
        summary = "12 passed across 11 assemblies, 126 required checks, 0 skipped."
        with patch("subprocess.run") as command:
            for status, text in ((0, summary + "\n::error::unexpected"), (1, summary), (0, "")):
                command.return_value = subprocess.CompletedProcess([], status, text)
                with self.assertRaises(RuntimeError):
                    live.verify(Path("results"), "timestamp")
            command.return_value = subprocess.CompletedProcess([], 0, summary + "\n")
            self.assertEqual(summary, live.verify(Path("results"), "timestamp"))
            self.assertEqual([str(live.VERIFIER), "results", "--integration", "--sql-server", "--live-since",
                              "timestamp"], command.call_args.args[0][-6:])


if __name__ == "__main__":
    unittest.main()
