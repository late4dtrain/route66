"""Check privilege and artifact boundaries of the shared workflow steps."""

import os
from pathlib import Path
import re
import subprocess
import tempfile
import textwrap
import unittest


ROOT = Path(__file__).resolve().parents[1] / ".github"
HANDOFF = (ROOT / "actions/receive-azure-handoff/action.yml").read_text(encoding="utf-8")
WORKFLOWS = ROOT / "workflows"


def job(file, name):
    content = (WORKFLOWS / (file + ".yml")).read_text(encoding="utf-8")
    return re.split(r"\n  [\w-]+:\n", content.split("\n  " + name + ":\n", 1)[1], maxsplit=1)[0]


class AzureWorkflowTests(unittest.TestCase):
    def test_all_receivers_use_the_trusted_checkout_and_exact_direction(self):
        for workflow, name, direction, step in (
            ("azure-terraform", "terraform", "recipient", "handoff"),
            ("azure-preflight", "handoff", "${{ matrix.incoming }}", "artifact"),
            ("integration-tests", "live", "envelope", "handoff"),
        ):
            body = job(workflow, name)
            before, after = body.split("uses: ./.github/actions/receive-azure-handoff")
            self.assertIn("ref: ${{ github.sha }}", before)
            self.assertIn("persist-credentials: false", before)
            self.assertIn("incoming: " + direction, after)
            self.assertIn("steps." + step + ".outputs.digest", after)
            if direction != "recipient":
                self.assertNotIn("id-token:", body)
                self.assertNotIn("secrets.", body)
                self.assertIn("if: always()", after)
                self.assertIn("unlink(missing_ok=True)", after)
            else:
                self.assertIn("uses: azure/login@", after)
        self.assertNotIn("actions/checkout", job("azure-preflight", "identity"))

    def test_handoff_only_exchanges_a_single_verified_artifact(self):
        self.assertIn("using: composite", HANDOFF)
        self.assertNotRegex(HANDOFF, r"secrets\.|id-token:|azure/login|candidate/|continue-on-error")
        self.assertIn("sha256sum -c -", HANDOFF)
        self.assertEqual(2, len(re.findall(r"uses: actions/[\w-]+@[0-9a-f]{40}\b", HANDOFF)))
        self.assertIn("artifact-ids: ${{ steps.artifact.outputs.id }}", HANDOFF)
        self.assertIn("digest-mismatch: error", HANDOFF)
        self.assertIn("skip-decompress: true", HANDOFF)
        self.assertIn("value: ${{ steps.artifact.outputs.digest }}", HANDOFF)
        self.assertIn("if: inputs.incoming == 'recipient'", HANDOFF)
        self.assertIn("run: python3 -B build/azure_handoff.py recipient", HANDOFF)
        self.assertIn('run: python3 -B build/azure_handoff.py wait "$INCOMING"', HANDOFF)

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
        manual = job("terraform-azure-live-plan", "target")
        self.assertIn("github.ref == 'refs/heads/main'", manual)
        self.assertIn("github.event_name == 'workflow_dispatch'", manual)
        self.assertIn("validate-terraform", manual)
        self.assertIn("needs: target", job("terraform-azure-live-plan", "plan"))

    def test_manual_and_release_paths_stay_separate(self):
        workflow = (WORKFLOWS / "integration-tests.yml").read_text(encoding="utf-8")
        self.assertIn("  workflow_dispatch:", workflow)
        self.assertNotRegex(workflow, r"nuget/login|nuget push|NUGET_USER|environment: nuget|statuses:|pull-requests:")
        self.assertIn("if: inputs.azure == false", job("integration-tests", "offline"))
        for name in ("live", "provision"):
            body = job("integration-tests", name)
            self.assertIn("needs: validate", body)
            self.assertIn("if: inputs.azure", body)
        lifecycle = job("azure-terraform", "terraform").split("uses: azure/login@")[0]
        self.assertIn('test "$(git rev-parse HEAD)" = "$CANDIDATE_SHA"', lifecycle)
        self.assertIn("provision/push/refs/tags/v*", lifecycle)
        self.assertIn("*/workflow_dispatch/refs/heads/main", lifecycle)
        self.assertNotIn("workflow_run", lifecycle)
        release = (WORKFLOWS / "release.yml").read_text(encoding="utf-8")
        self.assertIn('tags: ["v*"]', release)
        self.assertEqual(2, release.count("python3 -B build/release_gate.py"))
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

    def test_live_labels_are_checked_on_hosted_jobs_before_scheduling_both_runners(self):
        admission = job("integration-tests", "validate")
        labels = job("azure-terraform", "labels")
        for body in (admission, labels):
            self.assertIn("runs-on: ubuntu-24.04", body)
            self.assertNotRegex(body, r"secrets\.|id-token:|: write|continue-on-error|azure/login")
            self.assertIn("ref: ${{ github.sha }}", body)
            self.assertIn("persist-credentials: false", body)
            for role in ("SETUP", "TEST"):
                name = f"ROUTE66_AZURE_{role}_RUNNER"
                self.assertIn(name + ": ${{ vars." + name + " }}", body)
            self.assertIn("run: python3 -B build/azure_readiness.py --runner-labels", body)
        checkout, check = admission.split("uses: actions/checkout@")
        self.assertIn("if [[ \"$LIVE\" == true ]]", checkout)
        self.assertEqual(2, check.count("if: inputs.azure"))
        for name in ("provision", "live"):
            self.assertIn("needs: validate", job("integration-tests", name))
        self.assertIn("runs-on: ${{ vars.ROUTE66_AZURE_TEST_RUNNER }}", job("integration-tests", "live"))
        self.assertIn("if: inputs.operation == 'provision' || inputs.operation == 'apply' || inputs.operation == 'plan'",
                      labels)
        lifecycle = job("azure-terraform", "terraform")
        self.assertIn("needs: labels", lifecycle)
        self.assertIn("needs.labels.result == 'success' && !cancelled()", lifecycle)
        self.assertIn("vars.ROUTE66_AZURE_SETUP_RUNNER || (needs.labels.result == 'skipped' && 'ubuntu-24.04')", lifecycle)
        self.assertIn("always() && (inputs.operation == 'cleanup' || inputs.operation == 'destroy' || "
                      "inputs.operation == 'sweep' ||", lifecycle)

    def test_cleanup_and_purge_are_independent_of_test_success(self):
        for name in ("cleanup", "cleanup-partial", "purge"):
            body = job("integration-tests", name)
            self.assertIn("if: always() && inputs.azure && needs.validate.result == 'success'", body)
            self.assertNotIn("needs.live.result", body)
            self.assertIn("needs.validate.outputs.deployment", body)
        self.assertIn("needs.provision.result == 'success'", job("integration-tests", "cleanup"))
        partial = job("integration-tests", "cleanup-partial")
        for result in ("failure", "cancelled"):
            self.assertIn(f"needs.provision.result == '{result}'", partial)
        final = job("integration-tests", "result")
        self.assertIn("if: always()", final)
        for name in ("validate", "provision", "live", "cleanup", "purge"):
            self.assertIn(f"needs.{name}.result", final)


@unittest.skipUnless(os.name == "posix", "Execute the Linux Actions shell on a POSIX runner")
class LiveShellTests(unittest.TestCase):
    def gate(self, name, workflow="integration-tests", **env):
        body = job(workflow, name)
        script = textwrap.dedent(body.split("        run: |\n", 1)[1].split("\n      - ", 1)[0])
        with tempfile.TemporaryDirectory() as root:
            output = Path(root) / "output"
            result = subprocess.run(["bash", "-eo", "pipefail", "-c", script], cwd=root,
                                    env=dict(env, PATH=os.defpath, GITHUB_OUTPUT=str(output),
                                             GITHUB_STEP_SUMMARY=str(Path(root) / "summary")),
                                    capture_output=True, timeout=5)
            return result.returncode == 0, output.read_text().strip() if output.exists() else ""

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
                   RELEASE_SQL="true", CANDIDATE="a" * 40, PLANNED_ATTEMPT="1")
        for version in ("v1.0.0-pre.1", "v1.0.0"):
            tag = dict(env, GITHUB_REF="refs/tags/" + version)
            self.assertEqual((True, "deployment=ci-101-1"), self.gate("validate", **tag))
            self.assertEqual((False, ""), self.gate("validate", **dict(tag, GITHUB_RUN_ATTEMPT="2")))
            for key in ("ENABLED", "RECOVERY", "LIVE", "SQL", "CI_SQL", "RELEASE_SQL", "CANDIDATE"):
                with self.subTest(version=version, key=key):
                    self.assertEqual((False, ""), self.gate("validate", **dict(tag, **{key: "false"})))
        manual = dict(env, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch",
                      RELEASE_SQL="", CANDIDATE="")
        self.assertEqual((True, "deployment=ci-101-1"), self.gate("validate", **manual))
        self.assertEqual((True, ""), self.gate("validate", **dict(manual, LIVE="false", ENABLED="false")))
        for event in ("push", "pull_request", "pull_request_target", "workflow_run"):
            self.assertEqual((False, ""), self.gate("validate", **dict(manual, GITHUB_EVENT_NAME=event)))
        self.assertEqual((False, ""), self.gate("validate", **dict(manual, GITHUB_REF="refs/heads/other")))

    def test_only_successful_live_run_with_teardown_can_issue_verified(self):
        good = dict(LIVE="true", VALID="success", PROVISION="success", TEST="success",
                    CLEANUP="success", PURGE="success", OFFLINE="skipped")
        self.assertEqual((True, "verified=true"), self.gate("result", **good))
        for job_name in ("VALID", "PROVISION", "TEST", "CLEANUP", "PURGE"):
            for state in ("failure", "cancelled", "skipped", ""):
                with self.subTest(job_name=job_name, state=state):
                    self.assertEqual((False, ""), self.gate("result", **dict(good, **{job_name: state})))
        self.assertEqual((True, ""), self.gate("result", **dict(good, LIVE="false", OFFLINE="success")))
