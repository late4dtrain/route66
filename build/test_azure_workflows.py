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
        self.assertIn("LiveSqlProbe.csproj", job("component-tests", "test"))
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
        self.assertIn("run: python3 -B build/azure_handoff.py recipient", HANDOFF)
        self.assertIn('run: python3 -B build/azure_handoff.py wait "$INCOMING"', FETCH)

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

    def test_hosted_runners_exchange_addresses_before_checkout_and_use_separate_trusts(self):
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
        self.assertLess(tests.index("LiveSqlProbe.csproj"), tests.index("receive-azure-handoff"))
        self.assertLess(tests.index("receive-azure-handoff"), tests.index("path: candidate"))
        self.assertLess(tests.index("path: candidate"), tests.index("azure_handoff.py execute"))
        self.assertIn("DOCKER-USER", tests)
        for name in ("provision", "cleanup", "cleanup-partial"):
            self.assertIn("secrets.ROUTE66_AZURE_IDENTITIES", job("integration-tests", name))
        for name in ("destroy", "reconcile"):
            self.assertIn("secrets.ROUTE66_AZURE_IDENTITIES", job("terraform-azure-destroy", name))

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
        with tempfile.TemporaryDirectory() as root:
            output = Path(root) / "output"
            result = subprocess.run(["bash", "-eo", "pipefail", "-c", script], cwd=root,
                                    env=dict(env, PATH=os.defpath, GITHUB_OUTPUT=str(output),
                                             GITHUB_STEP_SUMMARY=str(Path(root) / "summary")),
                                    capture_output=True, timeout=5)
            return result.returncode == 0, output.read_text().strip() if output.exists() else ""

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
        for deferred in ("ci-101-1", "ci-101-2", "unknown"):
            self.assertEqual((False, ""), self.gate("result", **good, DEFERRED=deferred))
        for job_name in ("VALID", "PROVISION", "TEST", "CLEANUP", "PURGE"):
            for state in ("failure", "cancelled", "skipped", ""):
                with self.subTest(job_name=job_name, state=state):
                    self.assertEqual((False, ""), self.gate("result", **dict(good, **{job_name: state})))
        self.assertEqual((True, ""), self.gate("result", **dict(good, LIVE="false", OFFLINE="success")))
