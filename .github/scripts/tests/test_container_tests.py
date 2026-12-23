import io
import os
import signal
import subprocess
import sys
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, call, patch

import container_tests as jobs


WORKFLOW = (jobs.ROOT / ".github/workflows/component-tests.yml").read_text(encoding="utf-8")
COMPONENT, REST = WORKFLOW.split("\n  fork-components:", 1)
FORK, REST = REST.split("\n  containers:", 1)
MATRIX, CHECKS = REST.split("\n  checks:", 1)
TRUSTED_PR = ("github.event.pull_request.head.repo.id != null && "
              "github.event.pull_request.head.repo.id == github.event.repository.id && "
              "github.event.pull_request.user.type == 'User' && github.event.sender.type == 'User'")
EVENTS = "github.event_name == 'pull_request' || (github.event_name == 'push' && github.ref == 'refs/heads/main')"


class ContainerTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch("sys.stdout", new_callable=io.StringIO))

    def test_candidate_snapshot_does_not_import_candidate_build_helpers_or_runner_state(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp).resolve()
            candidate = directory / "candidate"
            (candidate / "src").mkdir(parents=True)
            (candidate / "src" / "Test.cs").write_text("class Test {}")
            (candidate / ".github/scripts").mkdir(parents=True)
            (candidate / ".github/scripts/container_tests.py").write_text("raise AssertionError()")
            archive = directory / "source.tar"
            with patch("subprocess.check_output", return_value=b"src/Test.cs\0") as git:
                jobs.snapshot(archive, candidate)
            self.assertEqual(candidate, git.call_args.kwargs["cwd"])
            self.assertNotIn(".github", git.call_args.args[0])
            with tarfile.open(archive) as source:
                self.assertEqual(["src/Test.cs"], source.getnames())
            with patch("subprocess.check_output", return_value=b"../source.tar\0"), self.assertRaises(ValueError):
                jobs.snapshot(archive, candidate)

    def test_unsafe_test_outputs_are_rejected_before_host_parsing(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            report = directory / "run.trx"
            for payload in (b"", b"<!DOCTYPE TestRun><TestRun/>", b"\0", b"x" * (8 * 1024 * 1024 + 1)):
                report.write_bytes(payload)
                with self.assertRaises(ValueError):
                    jobs.check_reports(directory)
            report.write_bytes(b"<TestRun/>")
            jobs.check_reports(directory)
            (directory / "second.trx").mkdir()
            with self.assertRaises(ValueError):
                jobs.check_reports(directory)

    def test_fork_jobs_use_base_tools_and_an_isolated_merge_archive(self):
        self.assertIn(f"if: github.event_name != 'pull_request' || ({TRUSTED_PR})", COMPONENT)
        self.assertIn(f"if: github.event_name == 'pull_request' && !({TRUSTED_PR})", FORK)
        self.assertIn("CONTROL_SHA: ${{ github.event.pull_request.base.sha }}", FORK)
        self.assertIn(f"(github.event_name == 'push' || ({TRUSTED_PR})) && github.sha || "
                      "github.event.pull_request.base.sha", " ".join(MATRIX.split()))
        for job in (FORK, MATRIX):
            self.assertIn("path: control", job)
            self.assertIn("ref: ${{ env.CONTROL_SHA }}", job)
            self.assertIn('[[ "$CONTROL_SHA" =~ ^[0-9a-f]{40}$ ]]', job)
            self.assertLess(job.index('test "$(git -C control rev-parse HEAD)" = "$CONTROL_SHA"'),
                            job.index("control/.github/scripts/"))
            self.assertIn("path: candidate", job)
            self.assertIn("ref: ${{ github.sha }}", job)
            self.assertNotRegex(job, r"secrets\.|id-token:|: write|continue-on-error|pull_request_target")
            self.assertEqual(2, job.count("persist-credentials: false"))
        self.assertIn('git -C candidate archive "$GITHUB_SHA" | bash control/.github/scripts/fork_components.sh', FORK)
        fast = (jobs.ROOT / ".github/scripts/fork_components.sh").read_text(encoding="utf-8")
        self.assertIn('test ! -e /var/run/docker.sock', fast)
        self.assertNotRegex(fast, r"--mount|--volume|--privileged|--network.host")

    def test_pull_requests_and_main_pushes_run_two_independent_read_only_suites(self):
        self.assertIn("  push:\n    branches: [main]", COMPONENT)
        self.assertIn("github.event.pull_request.number || github.run_id", COMPONENT)
        self.assertIn("cancel-in-progress: ${{ github.event_name == 'pull_request' }}", COMPONENT)
        self.assertIn("  pull_request:\n    types: [opened, reopened, synchronize, ready_for_review]", COMPONENT)
        self.assertIn("run-name: ${{ github.event_name == 'pull_request' && "
                      "format('PR {0} merge {1}', github.event.number, github.sha) || github.workflow }}", COMPONENT)
        self.assertIn("if: " + EVENTS + "\n", MATRIX)
        self.assertIn("name: Containers (${{ matrix.suite }})", MATRIX)
        self.assertIn("permissions:\n      contents: read", MATRIX)
        self.assertIn("timeout-minutes: 55", MATRIX)
        self.assertIn("fail-fast: false", MATRIX)
        self.assertEqual(2, MATRIX.count("- suite:"))
        for suite, image in (("full", "sql-server"), ("azure-sql", "azure-sql")):
            self.assertIn(f"- suite: {suite}\n            option: --accept-{image}-eula", MATRIX)
            self.assertIn(suite + ": ${{ steps.verified.outputs." + suite + " }}", MATRIX)
        self.assertIn("id: verified\n        shell: bash", MATRIX)
        self.assertLess(MATRIX.index('python3 -B control/.github/scripts/container_tests.py "$SUITE" "$LICENCE_OPTION" '
                                     '--candidate candidate | tee'), MATRIX.index('echo "$SUITE=success" >> "$GITHUB_OUTPUT"'))

    def test_aggregate_requires_the_right_component_path_and_both_cleanup_outputs(self):
        self.assertIn("name: PR and main checks", CHECKS)
        self.assertIn("if: always() && (" + EVENTS + ")\n", CHECKS)
        self.assertIn("needs: [test, fork-components, containers]", CHECKS)
        self.assertIn("permissions: {}", CHECKS)
        self.assertIn("timeout-minutes: 2", CHECKS)
        self.assertNotRegex(CHECKS, r"uses:|: write|continue-on-error|secrets\.|github\.token")
        self.assertIn("TRUSTED: >- ${{ github.event_name == 'push' || (" + TRUSTED_PR + ") }}",
                      " ".join(CHECKS.split()))
        for key, source in (("COMPONENT", "test.result"), ("ISOLATED", "fork-components.result"),
                            ("CONTAINERS", "containers.result"), ("FULL", "containers.outputs.full"),
                            ("AZURE_SQL", "containers.outputs.azure-sql")):
            self.assertIn(key + ": ${{ needs." + source + " }}", CHECKS)
        self.assertIn('case "$TRUSTED/$COMPONENT/$ISOLATED" in', CHECKS)
        self.assertIn("true/success/skipped|false/skipped/success) ;;", CHECKS)
        self.assertIn('if [[ "$CONTAINERS/$FULL/$AZURE_SQL" != success/success/success ]]', CHECKS)
        self.assertEqual(2, CHECKS.count("exit 1"))

    def test_licence_acceptance_must_be_explicit_and_for_the_selected_image(self):
        with patch.object(jobs, "Containers") as factory, patch("sys.stderr", new_callable=io.StringIO):
            for suite, other in (("full", "--accept-azure-sql-eula"), ("azure-sql", "--accept-sql-server-eula")):
                for flags in ([], [other]):
                    with patch.object(sys, "argv", ["job", suite, *flags]), self.assertRaises(SystemExit) as error:
                        jobs.main()
                    self.assertEqual(2, error.exception.code)
                for invalid in (False, "true", 1):
                    with self.assertRaises(ValueError):
                        jobs.run(suite == "azure-sql", invalid)
            factory.assert_not_called()

    def test_both_validates_licences_before_starting_and_runs_in_order(self):
        flags = ["--accept-sql-server-eula", "--accept-azure-sql-eula"]
        with patch.object(jobs, "run", return_value=1) as run, patch("sys.stderr", new_callable=io.StringIO):
            for flag in flags:
                with patch.object(sys, "argv", ["job", "both", flag]), self.assertRaises(SystemExit):
                    jobs.main()
            run.assert_not_called()
            with patch.object(sys, "argv", ["job", "both", *flags]):
                jobs.main()
            self.assertEqual(run.call_args_list, [call(False, True, jobs.ROOT), call(True, True, jobs.ROOT)])

    def test_both_stops_if_the_first_suite_or_its_cleanup_fails(self):
        with (patch.object(sys, "argv", ["job", "both", "--accept-sql-server-eula", "--accept-azure-sql-eula"]),
              patch.object(jobs, "run", side_effect=RuntimeError) as run, self.assertRaises(SystemExit)):
            jobs.main()
        run.assert_called_once_with(False, True, jobs.ROOT)

    def test_accepted_suite_reports_failure_without_private_tool_diagnostics(self):
        for suite, flag in (("full", "--accept-sql-server-eula"), ("azure-sql", "--accept-azure-sql-eula")):
            with (patch.object(sys, "argv", ["job", suite, flag]), patch("sys.stderr", new_callable=io.StringIO) as stderr,
                  patch.object(jobs, "run", side_effect=RuntimeError("private-value")) as run,
                  self.assertRaises(SystemExit) as error):
                jobs.main()
            run.assert_called_once_with(suite == "azure-sql", True, jobs.ROOT)
            self.assertTrue(error.exception.code)
            self.assertNotIn("private-value", str(error.exception) + sys.stdout.getvalue() + stderr.getvalue())
            self.assertNotIn("cleanup confirmed", sys.stdout.getvalue())

    def test_each_job_pulls_only_its_missing_pinned_images_once(self):
        for azure_sql in (False, True):
            services = jobs.Containers(azure_sql)
            expected = {"sdk", "sql"} if azure_sql else {"sdk", "sql", "rabbit", "mongo", "postgres", "tables", "bus"}
            self.assertEqual(expected, services.images.keys())
            engine = "azure-sql-db-server" if azure_sql else "server"
            self.assertTrue(services.images["sql"].startswith("mcr.microsoft.com/mssql/" + engine + ":"))
            for image in services.images.values():
                self.assertRegex(image, r"@sha256:[a-f0-9]{64}$")

            def docker(*args, **kwargs):
                if args[0] == "image" and args[-1] != jobs.SDK:
                    raise RuntimeError("not cached")

            with patch.object(services, "docker", side_effect=docker) as command:
                services.pull()
            pulls = [c.args[1] for c in command.call_args_list if c.args[0] == "pull"]
            self.assertCountEqual(set(services.images.values()) - {jobs.SDK}, pulls)

    def test_full_suite_uses_only_bridge_targets_and_keeps_credentials_off_the_command_line(self):
        ambient = {"ROUTE66_SERVICEBUS_CONNECTION_STRING": "external", "AZURE_CLIENT_ID": "ambient"}
        with patch.dict(os.environ, ambient):
            services = jobs.Containers(False)
        self.assertFalse(ambient.keys() & services.env.keys())
        services.created["sdk"] = "a" * 64

        def docker(*args, **kwargs):
            if args[0] == "logs":
                return "Server startup complete"
            return "b" * 64

        with patch.object(services, "docker", side_effect=docker) as command, patch("container_bus.ca", return_value="ca"):
            targets = services.full()
            services.test(targets, False)
        for key, endpoint in (("SERVICEBUS", "sb://bus:"), ("AZURE_TABLES", "http://tables:10002/"),
                              ("RABBITMQ", "@rabbit:5672"), ("MONGODB", "mongo:27017"),
                              ("SQLSERVER", "Server=sql,1433"), ("POSTGRESQL", "Host=postgres")):
            self.assertTrue(endpoint in targets[key])
        test = command.call_args
        self.assertNotIn("--filter", test.args)
        self.assertTrue(set(targets.values()) <= set(test.kwargs["variables"].values()))
        for c in command.call_args_list:
            if c.args[0] == "create":
                self.assertEqual(services.prefix, c.args[c.args.index("--network") + 1])
                self.assertFalse({"--publish", "-p", "-P", "--publish-all"} & set(c.args))
            for key, value in (c.kwargs.get("variables") or {}).items():
                if key.endswith(("PASSWORD", "PASS", "CONNECTION_STRING", "ACCOUNTS")):
                    self.assertFalse(value in " ".join(c.args))

    def test_azure_sql_wrong_engine_aborts_the_probe_before_tests(self):
        services = jobs.Containers(True)
        with (patch.object(services, "docker", return_value="a" * 64) as command,
              patch.object(services, "wait", side_effect=lambda name, probe: probe()),
              patch.object(services, "execute", side_effect=[True, True, RuntimeError("wrong engine")]) as execute,
              self.assertRaisesRegex(RuntimeError, "wrong engine")):
            services.azure_sql()
        self.assertIn(jobs.AZURE_SQL, command.call_args_list[0].args)
        args = execute.call_args.args
        self.assertIn("-b", args)
        self.assertEqual("route66_tests", args[args.index("-d") + 1])
        self.assertRegex(args[args.index("-Q") + 1], r"EngineEdition.*<> 5 .*SQL Azure.*THROW")

    def test_sdk_discards_output_without_hiding_command_failures(self):
        services = jobs.Containers(False)
        services.created["sdk"] = "a" * 64
        with patch("subprocess.run", return_value=Mock(returncode=0, stdout=None)) as run:
            services.dotnet("build", timeout=123)
            self.assertEqual(subprocess.DEVNULL, run.call_args.kwargs["stdout"])
            self.assertEqual(subprocess.DEVNULL, run.call_args.kwargs["stderr"])
            self.assertEqual(123, run.call_args.kwargs["timeout"])
            run.return_value.returncode = 1
            with self.assertRaises(RuntimeError):
                services.dotnet("test")

    def test_simulator_failures_show_only_the_service_and_probe_stage(self):
        services = jobs.Containers(False)
        with (patch.object(services, "docker", side_effect=["a" * 64, ""]),
              patch.object(jobs.Services, "wait", side_effect=RuntimeError("private-diagnostic")),
              self.assertRaises(RuntimeError)):
            services.full()
        self.assertEqual(["Starting bus container", "Checking Service Bus simulator"],
                         sys.stdout.getvalue().splitlines())

    def test_azure_sql_uses_only_the_sql_inventory_and_full_suite_requires_local_evidence(self):
        sql = Mock(FILTER="sql-only")
        sql.verify.return_value = 9
        services = jobs.Containers(True)
        with (patch.dict(sys.modules, container_sql=sql), tempfile.TemporaryDirectory() as directory,
              patch.object(services, "dotnet") as dotnet, patch("subprocess.run") as validator):
            results = Path(directory) / "results"
            since = services.test({"SQLSERVER": "private"}, True)
            self.assertEqual(("--filter", sql.FILTER), dotnet.call_args.args[-2:])
            self.assertEqual(9, jobs.verify(results, since, True))
            sql.verify.assert_called_once_with(results, since)
            validator.assert_not_called()
            validator.side_effect = subprocess.CalledProcessError(1, "verifier")
            with self.assertRaises(subprocess.CalledProcessError):
                jobs.verify(results, since, False)
            args = validator.call_args.args[0]
            self.assertTrue(validator.call_args.kwargs["check"])
            self.assertEqual(["--integration", "--sql-server", "--local-since", since], args[-6:-2])
            validator.side_effect = None
            sql.verify.side_effect = ValueError("missing SQL case")
            with self.assertRaisesRegex(ValueError, "missing SQL case"):
                jobs.verify(results, since, False)
            sql.verify.assert_called_with(results, since, full=True)

    def test_setup_test_or_cleanup_failures_prevent_verification_and_zero_results_cannot_pass(self):
        for failure in ("full", "test", "cleanup", "remove_network", None):
            services = jobs.Containers(False)
            for stage in ("check_engine", "pull", "docker", "build", "full", "test", "cleanup", "remove_network"):
                setattr(services, stage, Mock(side_effect=RuntimeError(stage) if stage == failure else None))
            with (self.subTest(failure=failure), patch.object(jobs, "Containers", return_value=services),
                  patch.object(jobs, "verify", return_value=0) as verify):
                with self.assertRaises(RuntimeError if failure else ValueError):
                    jobs.run(False, True)
                services.cleanup.assert_called_once()
                services.remove_network.assert_called_once()
                self.assertEqual(0 if failure else 1, verify.call_count)
                self.assertFalse(services.build.call_args.args[0].exists())

    def test_network_must_actually_disappear_after_removal(self):
        services = jobs.Containers(False)
        network = "a" * 64
        with patch.object(services, "docker", side_effect=[network, "", network]), self.assertRaises(RuntimeError):
            services.remove_network()

    def test_cancellation_during_cleanup_finishes_teardown_and_fails_the_run(self):
        services = jobs.Containers(False)
        previous = signal.getsignal(signal.SIGTERM)

        def interrupt():
            signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None)

        with (patch.object(services, "check_engine"), patch.object(services, "pull"),
              patch.object(services, "docker"), patch.object(services, "cleanup", side_effect=interrupt),
              patch.object(services, "remove_network") as remove, self.assertRaises(jobs.Cancelled)):
            with services.running():
                pass
        remove.assert_called_once()
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))

    def test_termination_during_readiness_cannot_be_retried_as_an_ordinary_probe_failure(self):
        services = jobs.Containers(False)
        previous = signal.getsignal(signal.SIGTERM)
        cid, network = "a" * 64, "b" * 64
        with (patch.object(services, "check_engine"), patch.object(services, "pull"),
              patch.object(services, "docker", side_effect=[network, cid, "", "", network, "", ""]) as command,
              patch("time.sleep", side_effect=AssertionError("Cancellation was retried")),
              self.assertRaises(jobs.Cancelled)):
            with services.running():
                services.wait("probe", lambda: signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None))
        self.assertEqual(previous, signal.getsignal(signal.SIGTERM))
        self.assertIn(call("rm", "--force", "--volumes", cid), command.call_args_list)
        self.assertIn(call("network", "rm", network), command.call_args_list)
        self.assertEqual("label=" + services.label, command.call_args.args[-1])
