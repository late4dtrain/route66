"""Check privilege and artifact boundaries of the shared workflow steps."""

import os
from pathlib import Path
import re
import subprocess
import tempfile
import textwrap
import unittest


ROOT = Path(__file__).resolve().parents[3] / ".github"
HANDOFF = (ROOT / "actions/receive-azure-handoff/action.yml").read_text(encoding="utf-8")
FETCH = (ROOT / "actions/fetch-azure-handoff/action.yml").read_text(encoding="utf-8")
WORKFLOWS = ROOT / "workflows"


def job(file, name):
    content = (WORKFLOWS / (file + ".yml")).read_text(encoding="utf-8")
    return re.split(r"\n  [\w-]+:\n", content.split("\n  " + name + ":\n", 1)[1], maxsplit=1)[0]


class AzureWorkflowTests(unittest.TestCase):
    def test_all_receivers_use_the_trusted_checkout_and_exact_direction(self):
        for workflow, name, direction, step in (
            ("azure-terraform", "main", "recipient", "handoff"),
            ("azure-preflight", "handoff", "${{ matrix.incoming }}", "artifact"),
            ("integration-tests", "live", "envelope", "handoff"),
        ):
            body = job(workflow, name)
            before, after = body.split("uses: ./.github/actions/receive-azure-handoff")
            self.assertIn("ref: ${{ github.sha }}", before)
            self.assertIn("persist-credentials: false", before)
            self.assertIn("incoming: " + direction, after)
            self.assertIn("steps." + step + ".outputs.digest", after)
            self.assertIn("if: always()", after)
            self.assertIn("azure_handoff.py dispose", after)
            self.assertIn("ORIGINAL_DEPLOYMENT:", body)
            if direction != "recipient":
                self.assertNotIn("id-token:", body)
                self.assertNotIn("secrets.", body)
            else:
                self.assertIn("uses: azure/login@", after)
        self.assertNotIn("actions/checkout", job("azure-preflight", "identity"))

    def test_handoff_verifies_the_three_ordered_artifacts(self):
        self.assertIn("using: composite", HANDOFF)
        self.assertNotRegex(HANDOFF + FETCH, r"secrets\.|id-token:|azure/login|candidate/|continue-on-error")
        installer = (ROOT / "actions/setup-age/action.yml").read_text(encoding="utf-8")
        self.assertIn("sha256sum -c -", installer)
        self.assertIn("uses: ./.github/actions/setup-age", HANDOFF)
        self.assertIn("uses: ./.github/actions/setup-age", job("component-tests", "test"))
        self.assertIn("AciRunner.csproj", job("component-tests", "test"))
        self.assertIn("azure_handoff.py setup", HANDOFF)
        self.assertLess(HANDOFF.index("incoming: setup"), HANDOFF.index("azure_handoff.py prepare"))
        self.assertEqual(2, HANDOFF.count("uses: ./.github/actions/fetch-azure-handoff"))
        self.assertRegex(FETCH, r"uses: actions/download-artifact@[0-9a-f]{40}\b")
        self.assertEqual(2, len(re.findall(r"uses: actions/[\w-]+@[0-9a-f]{40}\b", HANDOFF)))
        self.assertIn("artifact-ids: ${{ steps.artifact.outputs.id }}", FETCH)
        self.assertIn("digest-mismatch: error", FETCH)
        self.assertIn("skip-decompress: true", FETCH)
        self.assertIn("value: ${{ steps.artifact.outputs.digest }}", HANDOFF)
        self.assertIn("if: inputs.incoming == 'recipient'", HANDOFF)
        self.assertIn("run: python3 -B .github/scripts/azure_handoff.py recipient", HANDOFF)
        self.assertIn('run: python3 -B .github/scripts/azure_handoff.py wait "$INCOMING"', FETCH)

    def test_no_pr_path_to_live_deployment_or_azure_permissions(self):
        self.assertFalse((WORKFLOWS / "azure-pr-tests.yml").exists())
        for path in WORKFLOWS.glob("*.yml"):
            body = path.read_text(encoding="utf-8")
            with self.subTest(file=path.name):
                self.assertNotRegex(body, r"\bworkflow_run:|\bpull_request_target:|AZURE_PR_ENABLED|AZURE_MAINTAINERS")
                if "  pull_request:" in body:
                    self.assertNotRegex(body, r"id-token:|secrets\.|: write|azure/login|azure-terraform\.yml|integration-tests\.yml")
        plan = (WORKFLOWS / "terraform-azure-plan.yml").read_text(encoding="utf-8")
        self.assertIn("  pull_request:", plan)
        self.assertNotIn("workflow_dispatch", plan)
        self.assertIn("validate-terraform", job("terraform-azure-plan", "validate"))
        for filename in ("terraform-azure-live-plan.yml", "terraform-azure-apply.yml"):
            self.assertFalse((WORKFLOWS / filename).exists())

    def test_manual_and_release_paths_stay_separate(self):
        workflow = (WORKFLOWS / "integration-tests.yml").read_text(encoding="utf-8")
        self.assertIn("  workflow_dispatch:", workflow)
        self.assertNotRegex(workflow, r"nuget/login|nuget push|NUGET_USER|environment: nuget|statuses:|pull-requests:")
        self.assertIn("if: inputs.azure == false", job("integration-tests", "offline"))
        for name in ("live", "provision"):
            body = job("integration-tests", name)
            self.assertIn("needs: validate", body)
            self.assertIn("if: inputs.azure", body)
        lifecycle = job("azure-terraform", "main").split("uses: azure/login@")[0]
        self.assertIn('test "$(git rev-parse HEAD)" = "$CANDIDATE_SHA"', lifecycle)
        self.assertIn("provision/push/refs/tags/v*", lifecycle)
        self.assertIn("*/workflow_dispatch/refs/heads/main", lifecycle)
        self.assertNotIn("workflow_run", lifecycle)
        release = (WORKFLOWS / "release.yml").read_text(encoding="utf-8")
        self.assertIn('tags: ["v*", "!v-oidc-proof-*"]', release)
        self.assertEqual(2, release.count("python3 -B .github/scripts/release_gate.py"))
        test = job("release", "test")
        self.assertIn("needs: plan", test)
        self.assertIn("uses: ./.github/workflows/integration-tests.yml", test)
        self.assertIn("azure: true", test)
        self.assertIn("candidate_sha: ${{ needs.plan.outputs.commit }}", test)
        self.assertIn("planned_attempt: ${{ needs.plan.outputs.attempt }}", test)
        self.assertIn("secrets.AZURE_RELEASE_CLIENT_ID", test)
        self.assertIn("needs: [plan, test]", job("release", "verify-live"))
        self.assertIn('test "$RESULT/$VERIFIED" = success/true', job("release", "verify-live"))
        self.assertIn("needs: [plan, verify-live]", job("release", "pack"))
        self.assertIn("needs: [plan, pack, recheck]", job("release", "publish"))

    def test_hosted_runners_exchange_keys_before_checkout_and_use_separate_trusts(self):
        main = job("azure-terraform", "main")
        tag = job("azure-terraform", "release")
        tests = job("integration-tests", "live")
        for body in (main, tag, tests, job("integration-tests", "validate")):
            self.assertIn("runs-on: ubuntu-24.04", body)
            self.assertNotRegex(body, r"AZURE_\w+_RUNNER|ROUTE66_SQL_\w+_IPV4|BOOTSTRAP_|continue-on-error")
        self.assertIn("github.ref == 'refs/heads/main'", main)
        self.assertNotIn("environment:", main)
        self.assertIn("environment: azure-release", tag)
        self.assertIn("startsWith(github.ref, 'refs/tags/v')", tag)
        self.assertIn("steps: &lifecycle", main)
        self.assertIn("steps: *lifecycle", tag)
        self.assertLess(main.index("azure_access.py issuer"), main.index("uses: azure/login@"))
        self.assertIn("secrets.ROUTE66_AZURE_IDENTITIES", main)
        self.assertIn("secrets.ROUTE66_AZURE_IDENTITIES", job("release", "test"))
        self.assertNotRegex(tests, r"secrets\.|id-token:|azure/login|environment:|: write")
        self.assertNotIn("LiveSqlProbe", tests)
        self.assertLess(tests.index("receive-azure-handoff"), tests.index("path: candidate"))
        self.assertLess(tests.index("path: candidate"), tests.index("azure_handoff.py execute"))
        self.assertIn("DOCKER-USER", tests)
        for name in ("provision", "cleanup", "cleanup-partial"):
            self.assertIn("secrets.ROUTE66_AZURE_IDENTITIES", job("integration-tests", name))

    def test_manual_recovery_defaults_to_check_and_keeps_destroy_explicit(self):
        workflow = (WORKFLOWS / "terraform-azure-destroy.yml").read_text(encoding="utf-8")
        inputs = workflow.split("    inputs:\n", 1)[1].split("\npermissions:", 1)[0]
        operation, fields = inputs.split("      deployment_id:\n")
        self.assertIn("      operation:\n", operation)
        self.assertIn("type: choice", operation)
        self.assertIn("required: true", operation)
        self.assertIn("default: Check recovery", operation)
        self.assertEqual(["Check recovery", "Destroy deployment"], re.findall(r"^ +- (.+)$", operation, re.M))
        self.assertIn("      confirmation:\n", fields)
        for field in fields.split("      confirmation:\n"):
            self.assertIn("required: false", field)
            self.assertIn("type: string", field)

        enabled = "vars.ROUTE66_AZURE_RECOVERY_ENABLED == 'true'"
        manual = [enabled, "github.ref == 'refs/heads/main'", "github.event_name == 'workflow_dispatch'"]
        for name, expected in (
            ("check", [*manual, "github.ref_protected", "inputs.operation == 'Check recovery'",
                       "inputs.deployment_id == ''", "inputs.confirmation == ''"]),
            ("destroy", [*manual, "inputs.operation == 'Destroy deployment'", "inputs.deployment_id != ''",
                         "inputs.confirmation == 'DESTROY'"]),
            ("reconcile", [enabled, "github.event_name == 'schedule'"]),
        ):
            with self.subTest(job=name):
                body = job("terraform-azure-destroy", name)
                guard = body.split("if:", 1)[1].split("uses:", 1)[0].strip().removeprefix(">-")
                self.assertCountEqual(expected, " ".join(guard.split()).split(" && "))
                self.assertIn("uses: ./.github/workflows/azure-terraform.yml", body)
                self.assertEqual(["sweep" if name == "reconcile" else name], re.findall(r"^ +operation: (.+)$", body, re.M))
                if name == "destroy":
                    self.assertIn("confirmation: ${{ inputs.confirmation }}", body)
                    self.assertIn("original: ${{ inputs.deployment_id }}", body)
                else:
                    self.assertNotRegex(body, r"confirmation:|original:")

    def test_recovery_forwards_only_the_main_lifecycle_secrets(self):
        keys = ["ROUTE66_AZURE_IDENTITIES", "AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_SUBSCRIPTION_ID",
                "AZURE_TEST_RESOURCE_GROUP", "TERRAFORM_STATE_RESOURCE_GROUP_NAME",
                "TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "TERRAFORM_STATE_CONTAINER_NAME"]
        for name in ("check", "destroy", "reconcile"):
            with self.subTest(job=name):
                body = job("terraform-azure-destroy", name)
                supplied = body.split("    secrets:\n", 1)[1].strip().splitlines()
                self.assertCountEqual([key + ": ${{ secrets." + key + " }}" for key in keys],
                                      [line.strip() for line in supplied])
        lifecycle = job("azure-terraform", "main")
        installer = lifecycle.split("uses: hashicorp/setup-terraform@", 1)[1].split("with:", 1)[0]
        self.assertIn("if: inputs.operation != 'check'", installer)

    def test_cleanup_and_purge_are_independent_of_test_success(self):
        for name in ("cleanup", "cleanup-partial", "purge"):
            body = job("integration-tests", name)
            self.assertIn("if: always() && inputs.azure && needs.validate.result == 'success'", body)
            self.assertNotIn("needs.live.result", body)
            self.assertIn("needs.validate.outputs.deployment", body)
        cleanup = job("integration-tests", "cleanup")
        self.assertIn("needs.provision.result == 'success'", cleanup)
        self.assertIn("needs.provision.outputs.deferred != format('ci-{0}-{1}', github.run_id, github.run_attempt)", cleanup)
        partial = job("integration-tests", "cleanup-partial")
        self.assertIn("needs: [validate, provision, live]", partial)
        lifecycle = job("azure-terraform", "main")
        self.assertLess(lifecycle.index("uses: actions/upload-artifact@"), lifecycle.index("azure_deployment.py aci"))
        self.assertIn("inputs.operation == 'provision' && steps.deploy.outputs.deferred == ''", lifecycle)
        self.assertIn("needs.provision.result != 'success'", partial)
        self.assertNotIn("deferred", partial + job("integration-tests", "purge"))
        self.assertIn("azure_handoff.py purge-all", job("integration-tests", "purge"))
        workflow = (WORKFLOWS / "azure-terraform.yml").read_text()
        self.assertIn("jobs.main.outputs.deferred || jobs.release.outputs.deferred", workflow)
        self.assertIn("deferred: ${{ steps.deploy.outputs.deferred }}", job("azure-terraform", "main"))
        self.assertIn("outputs: *admission", job("azure-terraform", "release"))
        final = job("integration-tests", "result")
        self.assertIn("DEFERRED: ${{ needs.provision.outputs.deferred }}", final)
        self.assertIn("if: always()", final)
        for name in ("validate", "provision", "live", "cleanup", "purge"):
            self.assertIn(f"needs.{name}.result", final)


@unittest.skipUnless(os.name == "posix", "Execute the Linux Actions shell on a POSIX runner")
class LiveShellTests(unittest.TestCase):
    def gate(self, name, workflow="integration-tests", **env):
        body = job(workflow, name)
        script = textwrap.dedent(body.split("        run: |\n", 1)[1].split("\n      - ", 1)[0])
        if (workflow, name) == ("azure-terraform", "main"):
            script = 'git() { test "$*" = "rev-parse HEAD" && echo "$GITHUB_SHA"; }\n' + script
        with tempfile.TemporaryDirectory() as root:
            output = Path(root) / "output"
            result = subprocess.run(["bash", "-eo", "pipefail", "-c", script], cwd=root,
                                    env=dict(env, PATH=os.defpath, GITHUB_OUTPUT=str(output),
                                             GITHUB_STEP_SUMMARY=str(Path(root) / "summary")),
                                    capture_output=True, timeout=5)
            return result.returncode == 0, output.read_text().strip() if output.exists() else ""

    def test_recovery_check_requires_manual_main_without_destroy_arguments(self):
        env = dict(OPERATION="check", GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                   GITHUB_REF_PROTECTED="true", GITHUB_SHA="a" * 40, CANDIDATE_SHA="a" * 40, RECOVERY="true",
                   AZURE_ENABLED="false", ORIGINAL_DEPLOYMENT="", CONFIRMATION="")
        for change in ({}, dict(RECOVERY="false"), dict(RECOVERY=""), dict(GITHUB_EVENT_NAME="schedule"),
                       dict(GITHUB_EVENT_NAME="pull_request"), dict(GITHUB_REF="refs/heads/other"),
                       dict(GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.0.0"),
                       dict(CANDIDATE_SHA="b" * 40), dict(ORIGINAL_DEPLOYMENT="ci-123-1"),
                       dict(CONFIRMATION="DESTROY"), dict(OPERATION="destroy")):
            with self.subTest(change=change):
                accepted, _ = self.gate("main", workflow="azure-terraform", **(env | change))
                self.assertEqual(not change, accepted)
        for operation in (dict(OPERATION="cleanup"), dict(OPERATION="sweep", GITHUB_EVENT_NAME="schedule"),
                          dict(OPERATION="destroy", CONFIRMATION="DESTROY", ORIGINAL_DEPLOYMENT="ci-123-1")):
            with self.subTest(operation=operation):
                accepted, _ = self.gate("main", workflow="azure-terraform", **(env | operation))
                self.assertTrue(accepted)

    def test_manual_recovery_requires_only_the_selected_operation_to_succeed(self):
        body = job("terraform-azure-destroy", "manual-result")
        self.assertIn("needs: [check, destroy]", body)
        self.assertIn("if: always() && github.event_name == 'workflow_dispatch'", body)
        self.assertIn("CHECK: ${{ needs.check.result }}", body)
        self.assertIn("DESTROY: ${{ needs.destroy.result }}", body)
        expected = {"Check recovery": ("success", "skipped"), "Destroy deployment": ("skipped", "success")}
        for operation in (*expected, ""):
            for check in ("success", "failure", "skipped"):
                for destroy in ("success", "failure", "skipped"):
                    with self.subTest(operation=operation, check=check, destroy=destroy):
                        ok, _ = self.gate("manual-result", workflow="terraform-azure-destroy",
                                          OPERATION=operation, CHECK=check, DESTROY=destroy)
                        self.assertEqual(expected.get(operation) == (check, destroy), ok)

    def test_exactly_one_trusted_lifecycle_job_must_succeed(self):
        for event, ref, privileged in (("push", "refs/tags/v1.0.0-pre.1", "RELEASE"),
                                       ("workflow_dispatch", "refs/heads/main", "MAIN"),
                                       ("schedule", "refs/heads/main", "MAIN"),
                                       ("pull_request", "refs/heads/main", None)):
            for main in ("success", "skipped", "failure"):
                for tag in ("success", "skipped", "failure"):
                    result, _ = self.gate("result", workflow="azure-terraform", GITHUB_EVENT_NAME=event,
                                          GITHUB_REF=ref, MAIN=main, RELEASE=tag)
                    self.assertEqual(result, (privileged == "MAIN" and (main, tag) == ("success", "skipped")) or
                                     (privileged == "RELEASE" and (main, tag) == ("skipped", "success")))

    def test_partial_rerun_cannot_publish_an_earlier_live_pass(self):
        plan = job("release", "plan")
        self.assertIn('echo "attempt=$GITHUB_RUN_ATTEMPT" >> "$GITHUB_OUTPUT"', plan)
        self.assertIn("attempt: ${{ steps.commit.outputs.attempt }}", plan)
        for name in ("verify-live", "publish"):
            body = job("release", name)
            self.assertIn("PLANNED_ATTEMPT: ${{ needs.plan.outputs.attempt }}", body)
            for attempt in ("", "1", "2"):
                with self.subTest(job=name, planned=attempt):
                    result, _ = self.gate(name, workflow="release", GITHUB_RUN_ATTEMPT="2",
                                          PLANNED_ATTEMPT=attempt, RESULT="success", VERIFIED="true",
                                          ARTIFACT_ID="123")
                    self.assertEqual(attempt == "2", result)
        publish = job("release", "publish")
        self.assertLess(publish.index("PLANNED_ATTEMPT"), publish.index("uses: actions/download-artifact"))

    def test_live_admission_for_both_tag_types_and_manual_main_only(self):
        env = dict(GITHUB_EVENT_NAME="push", GITHUB_RUN_ID="101", GITHUB_RUN_ATTEMPT="1",
                   ENABLED="true", RECOVERY="true", LIVE="true", SQL="true", CI_SQL="true",
                   RELEASE_SQL="true", CANDIDATE="a" * 40, PLANNED_ATTEMPT="1", AZURE_TEST_LOCATION="uksouth")
        for version in ("v1.0.0-pre.1", "v1.0.0"):
            tag = dict(env, GITHUB_REF="refs/tags/" + version)
            self.assertEqual((True, "deployment=ci-101-1"), self.gate("validate", **tag))
            self.assertEqual((False, ""), self.gate("validate", **dict(tag, AZURE_TEST_LOCATION="")))
            self.assertEqual((False, ""), self.gate("validate", **dict(tag, GITHUB_RUN_ATTEMPT="2")))
            for key in ("ENABLED", "RECOVERY", "LIVE", "SQL", "CI_SQL", "RELEASE_SQL", "CANDIDATE"):
                with self.subTest(version=version, key=key):
                    self.assertEqual((False, ""), self.gate("validate", **dict(tag, **{key: "false"})))
        manual = dict(env, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch",
                      RELEASE_SQL="", CANDIDATE="")
        self.assertEqual((True, "deployment=ci-101-1"), self.gate("validate", **manual))
        for region in ("", "UK South", "uk/south", "a" * 32):
            self.assertEqual((False, ""), self.gate("validate", **dict(manual, AZURE_TEST_LOCATION=region)))
        offline = dict(manual, LIVE="false", ENABLED="false", AZURE_TEST_LOCATION="")
        self.assertEqual((True, ""), self.gate("validate", **offline))
        for event in ("push", "pull_request", "pull_request_target", "workflow_run"):
            self.assertEqual((False, ""), self.gate("validate", **dict(manual, GITHUB_EVENT_NAME=event)))
        self.assertEqual((False, ""), self.gate("validate", **dict(manual, GITHUB_REF="refs/heads/other")))

    def test_only_successful_live_run_with_teardown_can_issue_verified(self):
        good = dict(LIVE="true", VALID="success", PROVISION="success", TEST="success",
                    CLEANUP="success", PURGE="success", OFFLINE="skipped")
        self.assertEqual((True, "verified=true"), self.gate("result", **good))
        for deferred in ("ci-101-1", "ci-101-2", "unknown"):
            self.assertEqual((False, ""), self.gate("result", **good, DEFERRED=deferred))
        for job_name in ("VALID", "PROVISION", "TEST", "CLEANUP", "PURGE"):
            for state in ("failure", "cancelled", "skipped", ""):
                with self.subTest(job_name=job_name, state=state):
                    self.assertEqual((False, ""), self.gate("result", **dict(good, **{job_name: state})))
        self.assertEqual((True, ""), self.gate("result", **dict(good, LIVE="false", OFFLINE="success")))
