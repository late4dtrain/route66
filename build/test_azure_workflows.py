"""Check privilege and artifact boundaries of the shared workflow steps."""

from pathlib import Path
import re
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

    def test_disabled_live_checks_are_visible_before_any_azure_access(self):
        body = job("terraform-azure-plan", "readiness")
        self.assertIn("name: Azure prerequisites", body)
        self.assertIn("permissions: {}", body)
        self.assertNotRegex(body, r"uses:|secrets\.|continue-on-error")
        for key in ("CI_SQL_SERVER", "AZURE_RECOVERY_ENABLED", "AZURE_ENABLED", "AZURE_PR_ENABLED"):
            self.assertIn("vars.ROUTE66_" + key, body)
            self.assertIn("ROUTE66_" + key, body.split("for flag in ")[1].split("; do")[0])
        self.assertIn('exit "$failed"', body)
        coordinator = (WORKFLOWS / "azure-pr-tests.yml").read_text(encoding="utf-8")
        self.assertIn("branches-ignore: [main]", coordinator)
        self.assertIn("github.event.workflow_run.event == 'pull_request'", coordinator)
        self.assertIn("python3 -B build/azure_pr.py blocked", coordinator)
        self.assertIn("needs.select.result == 'failure'", coordinator)
        self.assertEqual(2, coordinator.count("python3 -B build/release_gate.py --before-live"))
        self.assertNotIn("id-token:", job("azure-pr-tests", "blocked"))
        self.assertNotIn("id-token:", job("azure-pr-tests", "report"))
