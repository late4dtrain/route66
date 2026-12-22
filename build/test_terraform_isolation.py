import re
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = (ROOT / ".github/workflows/terraform-azure-plan.yml").read_text(encoding="utf-8")
VALIDATE = WORKFLOW.split("\n  validate:", 1)[1].split("\n  target:", 1)[0]
DIRECTORY = ROOT / ".github/actions/validate-terraform"
ACTION = (DIRECTORY / "action.yml").read_text(encoding="utf-8")
SCRIPT = (DIRECTORY / "validate.sh").read_text(encoding="utf-8")


class TerraformIsolationTests(unittest.TestCase):
    def test_fork_and_bot_prs_must_use_the_base_action_against_the_merge_revision(self):
        self.assertIn("  pull_request:\n    types: [opened, reopened, synchronize, ready_for_review]", WORKFLOW)
        self.assertEqual(2, VALIDATE.count("persist-credentials: false"))
        self.assertIn("contents: read", VALIDATE)
        self.assertIn("github.event.pull_request.head.repo.id != null", VALIDATE)
        self.assertIn("github.event.pull_request.head.repo.id == github.event.repository.id", VALIDATE)
        self.assertIn("github.event.pull_request.user.type == 'User' && github.event.sender.type == 'User'", VALIDATE)
        self.assertIn("&& github.sha || github.event.pull_request.base.sha", VALIDATE)
        self.assertIn("path: control\n          ref: ${{ env.CONTROL_SHA }}", VALIDATE)
        self.assertIn("path: candidate\n          ref: ${{ github.sha }}", VALIDATE)
        self.assertLess(VALIDATE.index('test "$(git -C control rev-parse HEAD)" = "$CONTROL_SHA"'),
                        VALIDATE.index("uses: ./control/.github/actions/validate-terraform"))
        self.assertIn("using: composite", ACTION)
        self.assertIn('run: bash "$GITHUB_ACTION_PATH/validate.sh"', ACTION)
        self.assertNotRegex(VALIDATE + ACTION + SCRIPT,
                            r"secrets\.|id-token:|: write|continue-on-error|--privileged|--volume|uses: \./candidate")

    def test_every_root_runs_in_an_offline_non_root_container(self):
        self.assertIn('test "$(git -C candidate rev-parse HEAD)" = "$GITHUB_SHA"', SCRIPT)
        self.assertRegex(SCRIPT, r"image=hashicorp/terraform:[\d.]+@sha256:[a-f0-9]{64}\s")
        for flag in ('--user "$(id -u):$(id -g)"', "--cap-drop ALL", "--security-opt no-new-privileges",
                     "--read-only", "test ! -e /var/run/docker.sock"):
            self.assertIn(flag, SCRIPT)

        _, candidate = SCRIPT.split("for root in deploy/azure/terraform deploy/azure/bootstrap deploy/azure/access; do", 1)
        self.assertIn('git -C candidate archive "$GITHUB_SHA:$root" |', candidate)
        self.assertIn('docker run "${sandbox[@]}" --network none', candidate)
        self.assertEqual(1, SCRIPT.count("--mount"))
        self.assertIn('source=$mirror,target=/providers.tar,readonly', candidate)
        for command in ("fmt -check -recursive", "init -backend=false -input=false -lockfile=readonly -plugin-dir=/tmp/mirror",
                        "validate -no-color", "test -no-color"):
            self.assertIn("terraform " + command + " || exit", candidate)

    def test_networked_container_receives_only_fixed_declarations_matching_all_locks(self):
        downloader, declarations = SCRIPT.split("<<'PROVIDERS'\n", 1)
        self.assertNotRegex(downloader, r"--mount|git -C candidate archive")
        self.assertIn("terraform providers mirror -platform=linux_amd64", downloader)
        declarations = declarations.split("\nPROVIDERS", 1)[0]
        versions = set(re.findall(r'source = "([^"]+)", version = "= ([\d.]+)"', declarations.lower()))
        self.assertEqual({"hashicorp/azurerm", "azure/azapi"}, {name for name, _ in versions})
        for root in ("terraform", "bootstrap", "access"):
            lock = (ROOT / "deploy/azure" / root / ".terraform.lock.hcl").read_text(encoding="utf-8")
            locked = set(re.findall(r'provider "registry\.terraform\.io/([^"]+)" \{\s*version\s*= "([\d.]+)"', lock))
            required = versions if root == "terraform" else {v for v in versions if v[0] == "hashicorp/azurerm"}
            self.assertEqual(required, locked, root)
