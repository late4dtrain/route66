import os
import signal
import subprocess
import tempfile
import unittest
from contextlib import nullcontext
from pathlib import Path
from unittest.mock import call, patch

import run_live_tests as live


SUFFIX = "f" * 20
NAMESPACE = "route66-tests-" + SUFFIX
ACCOUNT = "r66t" + SUFFIX
BUS = "servicebus_connection_string"
TABLES = "storage_connection_string"
KEY = "x" * 43 + "="
PROFILES = {
    BUS: f"Endpoint=sb://{NAMESPACE}.servicebus.windows.net/;SharedAccessKeyName=route66-tests;SharedAccessKey={KEY}",
    TABLES: f"DefaultEndpointsProtocol=https;AccountName={ACCOUNT};AccountKey={KEY};EndpointSuffix=core.windows.net",
}


class LiveTests(unittest.TestCase):
    def test_acceptance_and_recorded_endpoints_are_required_before_starting_services(self):
        with patch.object(live, "LiveServices") as services, patch("socket.create_connection") as connect:
            for acceptance in (False, "true", 1):
                with self.assertRaises(ValueError):
                    live.run(Path("."), PROFILES, NAMESPACE, ACCOUNT, acceptance)
            for profiles, namespace, account in (
                (PROFILES, NAMESPACE + ".other", ACCOUNT), (PROFILES, NAMESPACE, ACCOUNT[:-1] + "0"),
                ({**PROFILES, "other": "ignored"}, NAMESPACE, ACCOUNT),
                ({BUS: PROFILES[BUS]}, NAMESPACE, ACCOUNT),
            ):
                with self.assertRaises(ValueError):
                    live.run(Path("."), profiles, namespace, account, True)
            for field, value in (
                (BUS, PROFILES[BUS].replace(NAMESPACE, "other")),
                (BUS, PROFILES[BUS].replace(NAMESPACE + ".servicebus.windows.net", "localhost")),
                (BUS, PROFILES[BUS].replace("route66-tests;", "RootManageSharedAccessKey;")),
                (BUS, PROFILES[BUS] + ";Endpoint=sb://localhost/"),
                (BUS, PROFILES[BUS].replace(KEY, "")),
                (TABLES, PROFILES[TABLES].replace(ACCOUNT, "devstoreaccount1")),
                (TABLES, PROFILES[TABLES].replace("https", "http")),
                (TABLES, PROFILES[TABLES] + ";TableEndpoint=http://127.0.0.1"),
                (TABLES, PROFILES[TABLES].replace(KEY, "x\n")),
            ):
                with self.subTest(field=field), self.assertRaises(ValueError):
                    live.run(Path("."), {**PROFILES, field: value}, NAMESPACE, ACCOUNT, True)
            services.assert_not_called()
            connect.assert_not_called()

    def test_only_private_snapshot_and_fresh_results_go_to_the_test_container(self):
        with (tempfile.TemporaryDirectory() as workspace, patch.object(live, "LiveServices") as factory,
              patch.object(live, "tls_ready", return_value=True) as probe, patch.object(live, "verify") as verify):
            candidate = Path(workspace) / "candidate"
            candidate.mkdir()
            (candidate / "README.md").touch()
            (candidate / ".git").mkdir()
            (Path(workspace) / "control").touch()

            def test(source, results, targets):
                self.assertFalse((source / ".git").exists())
                self.assertFalse((source / "control").exists())
                self.assertTrue((source / "README.md").exists())
                self.assertNotEqual(candidate, source)
                self.assertFalse(list(results.iterdir()))
                self.assertEqual({"SERVICEBUS", "AZURE_TABLES", "SQLSERVER"}, targets.keys())
                return "timestamp"

            services = factory.return_value
            services.network.return_value = nullcontext()
            services.provision_data_services.return_value = {"SQLSERVER": "generated"}
            services.wait.side_effect = lambda name, check: check()
            services.test.side_effect = test
            self.assertEqual(verify.return_value, live.run(candidate, PROFILES, NAMESPACE, ACCOUNT, True))
            self.assertEqual([call(NAMESPACE + ".servicebus.windows.net", 443),
                              call(NAMESPACE + ".servicebus.windows.net", 5671),
                              call(ACCOUNT + ".table.core.windows.net", 443)], probe.call_args_list)
            source, results, _ = services.test.call_args.args
            verify.assert_called_once_with(results, "timestamp")
            self.assertFalse(source.exists() or results.exists())

    def test_container_never_gets_runner_identity_control_files_or_filtered_tests(self):
        targets = live.live_targets(PROFILES, NAMESPACE, ACCOUNT)
        services = live.LiveServices()
        with (patch.object(os, "getuid", return_value=1000, create=True),
              patch.object(services, "docker", side_effect=["a" * 64, "", "0"]) as docker):
            services.test(Path("source"), Path("results"), targets)
        create = docker.call_args_list[0]
        args = create.args
        self.assertNotIn(KEY, str(args))
        self.assertFalse(set(args) & {"--publish", "--privileged", "--filter", "--volume"})
        self.assertEqual(["type=bind,source=source,target=/source", "type=bind,source=results,target=/results"],
                         [args[i + 1] for i, option in enumerate(args) if option == "--mount"])
        self.assertEqual({"ROUTE66_SERVICEBUS_CONNECTION_STRING", "ROUTE66_AZURE_TABLES_CONNECTION_STRING",
                          "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT", "HOME"}, create.kwargs["variables"].keys())
        self.assertEqual("none", args[args.index("--log-driver") + 1])
        self.assertEqual("ALL", args[args.index("--cap-drop") + 1])
        self.assertIn("no-new-privileges", args)
        self.assertEqual(("dotnet", "test", "src/Route66.slnx", "--configuration", "Release",
                          "--logger", "trx", "--results-directory", "/results"), args[args.index("dotnet"):])
        self.assertEqual(call("wait", "a" * 64, timeout=1800), docker.call_args)

    def test_cleanup_on_timeout_only_removes_the_created_network_after_containers(self):
        services = live.LiveServices()
        network = "b" * 64
        with (patch.object(services, "check_engine"),
              patch.object(services, "docker", side_effect=[network, "", "", network, ""]) as docker,
              self.assertRaises(subprocess.TimeoutExpired)):
            with services.network():
                raise subprocess.TimeoutExpired("docker", 1)
        self.assertEqual(["network", "ps", "ps", "network", "network"], [c.args[0] for c in docker.call_args_list])
        self.assertEqual("label=" + services.label, docker.call_args_list[-2].args[-1])
        self.assertEqual(call("network", "rm", network), docker.call_args)

    def test_termination_during_a_probe_interrupts_retries_and_cleans_up(self):
        services = live.LiveServices()
        previous = signal.getsignal(signal.SIGTERM)
        network, cid = "b" * 64, "c" * 64
        with (patch.object(services, "check_engine"),
              patch.object(services, "docker", side_effect=[network, cid, "", "", network, ""]) as docker,
              self.assertRaises(live.Cancelled)):
            with services.network():
                services.wait("service", lambda: signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None))
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))
        self.assertIn(call("rm", "--force", "--volumes", cid), docker.call_args_list)
        self.assertEqual(call("network", "rm", network), docker.call_args)

    def test_interrupted_network_creation_reconciles_the_label_and_restores_signal_handling(self):
        services = live.LiveServices()
        previous = signal.getsignal(signal.SIGTERM)
        network = "d" * 64
        with (patch.object(services, "check_engine"),
              patch.object(services, "docker", side_effect=[RuntimeError(), "", "", network, ""]) as docker,
              self.assertRaises(RuntimeError)):
            with services.network():
                self.fail("network creation failed")
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))
        self.assertEqual(call("network", "rm", network), docker.call_args)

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
