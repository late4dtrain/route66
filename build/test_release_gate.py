import io
import json
import os
import subprocess
import unittest
from unittest.mock import call, patch

import release_gate


COMMIT = "a" * 40
TAG_OBJECT = "b" * 40
HEAD = "c" * 40
REPOSITORY = "example/route66"


class ReleaseGateTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {"GITHUB_SHA": TAG_OBJECT, "GITHUB_REPOSITORY": REPOSITORY}))
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch.object(release_gate, "command"))
        self.pr = {
            "number": 17, "merged_at": "2026-01-01T10:00:00Z", "merge_commit_sha": COMMIT,
            "base": {"ref": "main"}, "head": {"sha": HEAD},
        }
        self.run_info = {
            "id": 1001, "run_number": 12, "event": "pull_request", "head_sha": HEAD,
            "path": ".github/workflows/component-tests.yml", "updated_at": "2026-01-01T09:58:00Z",
            "status": "completed", "conclusion": "success",
            "pull_requests": [{"number": 17, "base": {"ref": "main"}}],
        }

    def gate(self, *runs, total=None):
        self.command.side_effect = [
            f"{COMMIT}\n{COMMIT}\n", json.dumps([self.pr]),
            json.dumps({"workflow_runs": runs, "total_count": len(runs) if total is None else total}),
        ]
        return release_gate.main()

    def test_tag_is_peeled_and_the_pr_head_is_used_for_the_workflow_query(self):
        self.assertEqual(0, self.gate(self.run_info))
        self.assertEqual([
            call("git", "rev-parse", "HEAD", TAG_OBJECT + "^{commit}"),
            call("gh", "api", "--method", "GET", f"repos/{REPOSITORY}/commits/{COMMIT}/pulls?per_page=100"),
            call("gh", "api", "--method", "GET", f"repos/{REPOSITORY}/actions/workflows/component-tests.yml/runs"
                 f"?event=pull_request&head_sha={HEAD}&per_page=100"),
        ], self.command.call_args_list)

    def test_different_checkout_or_unmerged_commit_never_reaches_the_run_query(self):
        self.command.return_value = f"{COMMIT}\n{HEAD}\n"
        self.assertEqual(1, release_gate.main())
        self.command.assert_called_once()
        for change in ({"merged_at": None}, {"merge_commit_sha": HEAD}, {"base": {"ref": "other"}}):
            with self.subTest(change=change), patch.dict(self.pr, change):
                self.command.reset_mock()
                self.assertEqual(1, self.gate(self.run_info))
                self.assertEqual(2, self.command.call_count)

    def test_success_must_belong_to_this_pr_final_head_workflow_and_target_branch(self):
        for change in (
            {"event": "push"}, {"head_sha": COMMIT}, {"path": ".github/workflows/other.yml"},
            {"pull_requests": []}, {"pull_requests": [{"number": 18, "base": {"ref": "main"}}]},
            {"pull_requests": [{"number": 17, "base": {"ref": "other"}}]},
        ):
            with self.subTest(change=change):
                self.assertEqual(1, self.gate(self.run_info | change))

    def test_cannot_use_an_older_success_or_a_pass_after_merge(self):
        for change in ({"conclusion": "failure"}, {"status": "queued", "conclusion": None},
                       {"conclusion": "cancelled"}, {"updated_at": "2026-01-01T10:00:01Z"}):
            newer = self.run_info | {"run_number": 13} | change
            with self.subTest(change=change):
                self.assertEqual(1, self.gate(self.run_info, newer))
                self.assertEqual(1, self.gate(newer, self.run_info))

    def test_no_runs_incomplete_response_and_api_failure_block_publication(self):
        self.assertEqual(1, self.gate())
        self.assertEqual(1, self.gate(self.run_info, total=101))
        self.command.side_effect = [f"{COMMIT}\n{COMMIT}\n", "invalid response"]
        self.assertEqual(1, release_gate.main())
        self.command.side_effect = subprocess.CalledProcessError(1, "gh", stderr="private error details")
        self.assertEqual(1, release_gate.main())
        self.assertNotIn("private error details", self.output.getvalue())
