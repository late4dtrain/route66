import copy
import io
import json
import os
import subprocess
import unittest
from pathlib import Path
from unittest.mock import patch

import release_gate


BASE = "a" * 40
HEAD = "b" * 40
MERGE = "c" * 40
COMMIT = "d" * 40
TREE = "e" * 40
TAG = "f" * 40
REPOSITORY = "example/route66"
REPORT = f"report PR 17 head {HEAD} merge {MERGE} tests 1001.2"
URL = f"https://github.com/{REPOSITORY}/actions/runs/1003"


def at(minute):
    return f"2026-01-01T10:{minute:02}:00Z"


def history(workflow, commit):
    return f"actions/workflows/{workflow}/runs?event=pull_request&head_sha={commit}&per_page=100"


class ReleaseGateTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_SHA": TAG, "GITHUB_REPOSITORY": REPOSITORY, "GITHUB_REPOSITORY_ID": "8"
        }))
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch("subprocess.run", side_effect=self.github))
        self.repo = {"id": 8}
        self.link = {"number": 17, "base": {"sha": BASE, "ref": "main", "repo": self.repo},
                     "head": {"sha": HEAD, "repo": self.repo}}
        self.pr = copy.deepcopy(self.link) | {
            "state": "closed", "draft": False, "merged": True, "merged_at": at(30),
            "mergeable": False, "merge_commit_sha": COMMIT
        }
        self.tested = {"sha": MERGE, "parents": [{"sha": BASE}, {"sha": HEAD}], "tree": {"sha": TREE}}
        self.merged = {"sha": COMMIT, "parents": [{"sha": BASE}], "tree": {"sha": TREE}}
        self.statuses = [
            {"state": state, "context": "Route66 / Azure integration", "target_url": URL,
             "creator": {"login": "github-actions[bot]", "type": "Bot"},
             "description": f"PR 17 base {BASE} merge {MERGE}", "created_at": at(minute)}
            for state, minute in (("success", 26), ("pending", 14))
        ]
        self.responses = {
            "pulls/17": self.pr, f"commits/{COMMIT}/pulls?per_page=100": [self.pr],
            f"commits/{HEAD}/statuses?per_page=100": self.statuses,
            f"git/commits/{MERGE}": self.tested, f"git/commits/{COMMIT}": self.merged,
            "git/ref/heads/main": {"object": {"sha": BASE}}
        }
        self.components = self.workflow(1, "component-tests.yml", ["test", "Containers (full)", "Containers (azure-sql)"])
        self.terraform = self.workflow(2, "terraform-azure-plan.yml", ["validate", "Azure prerequisites"])
        self.coordinator = self.workflow(3, "azure-pr-tests.yml", [
            "select", "pending", "test / validate", "test / provision / terraform", "test / live",
            "test / cleanup / terraform", "test / purge", "test / result", REPORT
        ])
        self.push = self.components | dict(id=1004, event="push", head_sha=COMMIT, head_branch="main",
                                           pull_requests=[], updated_at=at(33))
        self.main_runs = dict(total_count=1, workflow_runs=[self.push])
        self.responses[f"actions/workflows/component-tests.yml/runs?event=push&branch=main&head_sha={COMMIT}&per_page=100"] = self.main_runs
        job = self.responses["actions/runs/1001/attempts/2/jobs?per_page=100"]["jobs"][0]
        self.responses["actions/runs/1004/attempts/2/jobs?per_page=100"] = dict(
            total_count=1, jobs=[job | dict(run_id=1004, head_sha=COMMIT)])
        self.checkout = COMMIT
        self.tagged = COMMIT

    def workflow(self, ident, filename, names):
        live = ident == 3
        workflow = {"id": ident, "state": "active", "path": ".github/workflows/" + filename}
        run = {
            "workflow_id": ident, "id": 1000 + ident, "run_number": 12, "run_attempt": 2 if ident == 1 else 1,
            "event": "workflow_run" if live else "pull_request", "head_sha": BASE if live else HEAD,
            "head_branch": "main" if live else "feature/test", "path": workflow["path"],
            "status": "completed", "conclusion": "success", "updated_at": at(28 if live else 10),
            "repository": self.repo, "head_repository": self.repo, "pull_requests": [] if live else [self.link],
        }
        self.responses["actions/workflows/" + filename] = workflow
        self.responses[f"actions/runs/{run['id']}"] = run
        if not live:
            self.responses[history(filename, HEAD)] = {"total_count": 1, "workflow_runs": [run]}
            self.responses[history(filename, MERGE)] = {"total_count": 0, "workflow_runs": []}
        jobs = [{
            "run_id": run["id"], "run_attempt": run["run_attempt"], "head_sha": run["head_sha"],
            "name": name, "status": "completed", "conclusion": "success",
            "started_at": at(25 if name == REPORT else 13), "completed_at": at(27 if name == REPORT else 15)
        } for name in names]
        self.responses[f"actions/runs/{run['id']}/attempts/{run['run_attempt']}/jobs?per_page=100"] = {
            "total_count": len(jobs), "jobs": jobs
        }
        return run

    @property
    def azure_jobs(self):
        return self.responses["actions/runs/1003/attempts/1/jobs?per_page=100"]["jobs"]

    def github(self, command, **kwargs):
        self.assertTrue(kwargs["check"])
        self.assertTrue(kwargs["capture_output"])
        self.assertLessEqual(kwargs["timeout"], 60)
        if command[0] == "git":
            self.assertEqual(["git", "rev-parse", "HEAD"], command[:3])
            result = self.checkout
            if len(command) > 3:
                self.assertEqual(TAG + "^{commit}", command[3])
                result += "\n" + self.tagged
        else:
            self.assertEqual(["gh", "api", "--method", "GET"], command[:4])
            self.assertTrue(command[4].startswith(f"repos/{REPOSITORY}/"))
            path = command[4].removeprefix(f"repos/{REPOSITORY}/")
            self.assertIn(path, self.responses)
            result = json.dumps(self.responses[path])
        return subprocess.CompletedProcess(command, 0, result if kwargs.get("text") else result.encode())

    def open_pr(self):
        self.checkout = BASE
        self.pr.update(state="open", merged=False, merged_at=None, merge_commit_sha=MERGE, mergeable=True)

    def test_release_requires_successful_main_push_on_the_exact_merged_commit(self):
        for change in (dict(event="pull_request"), dict(head_branch="other"), dict(head_sha=HEAD),
                       dict(status="in_progress"), dict(conclusion="cancelled")):
            with self.subTest(change=change), patch.dict(self.push, change):
                self.assertEqual(1, release_gate.main())
        with patch.dict(self.main_runs, total_count=0, workflow_runs=[]):
            self.assertEqual(1, release_gate.main())
        failed = self.push | dict(run_number=13, conclusion="failure")
        with patch.dict(self.main_runs, total_count=2, workflow_runs=[self.push, failed]):
            self.assertEqual(1, release_gate.main())

    def test_exact_tagged_squash_or_merge_after_verified_live_tests(self):
        self.assertEqual(0, release_gate.main())
        self.merged["parents"].append({"sha": HEAD})
        self.assertEqual(0, release_gate.main())
        # GitHub removes workflow PR links when the PR is merged.
        self.terraform["pull_requests"] = self.components["pull_requests"] = []
        self.assertEqual(0, release_gate.main())

    def test_no_live_spend_or_status_when_terraform_is_pending_or_skipped(self):
        self.open_pr()
        with patch.dict(os.environ, PR_NUMBER="17", GITHUB_SHA=BASE, BASE_SHA=BASE,
                        HEAD_SHA=HEAD, CANDIDATE_SHA=MERGE):
            self.assertEqual(0, release_gate.main(["--before-live"]))
            with patch.dict(self.terraform, status="in_progress", conclusion=None):
                self.assertEqual(1, release_gate.main(["--before-live"]))
            attempt = self.terraform["run_attempt"]
            self.responses[f"actions/runs/1002/attempts/{attempt}/jobs?per_page=100"]["jobs"][0]["conclusion"] = "skipped"
            self.assertEqual(1, release_gate.main(["--before-live"]))

    def test_merge_requires_a_trusted_base_checkout_and_current_candidate(self):
        self.open_pr()
        self.assertEqual(0, release_gate.main(["--pr", "17"]))
        self.assertEqual(MERGE, release_gate.check_pr(17).candidate_sha)
        self.checkout = HEAD
        self.assertEqual(1, release_gate.main(["--pr", "17"]))
        self.checkout = BASE
        for change in ({"state": "closed"}, {"draft": True}, {"mergeable": None}, {"mergeable": False}):
            with self.subTest(change=change), patch.dict(self.pr, change):
                self.assertEqual(1, release_gate.main(["--pr", "17"]))
        with patch.dict(self.components, {"pull_requests": []}):
            self.assertEqual(1, release_gate.main(["--pr", "17"]))
        self.responses["git/ref/heads/main"]["object"]["sha"] = COMMIT
        self.assertEqual(1, release_gate.main(["--pr", "17"]))

    def test_different_checkout_unmerged_commit_or_substituted_tree_blocks_a_tag(self):
        self.tagged = MERGE
        self.assertEqual(1, release_gate.main())
        self.tagged = COMMIT
        for target, change in (
            (self.pr, {"merged_at": None}), (self.pr, {"merge_commit_sha": HEAD}), (self.pr, {"merged": False}),
            (self.pr["base"], {"ref": "other"}), (self.pr["head"], {"repo": {"id": 999}}),
            (self.merged, {"parents": [{"sha": HEAD}]}), (self.merged, {"tree": {"sha": HEAD}}),
            (self.tested, {"parents": [{"sha": BASE}, {"sha": COMMIT}]}),
        ):
            with self.subTest(change=change), patch.dict(target, change):
                self.assertEqual(1, release_gate.main())

    def test_every_mandatory_job_must_have_exactly_one_success_on_the_right_attempt(self):
        for path, result in self.responses.items():
            if "/jobs?" not in path:
                continue
            for job in result["jobs"]:
                for change in ({"conclusion": "skipped"}, {"conclusion": "failure"}, {"run_attempt": 5},
                               {"name": "unrelated"}, {"head_sha": TREE}, {"status": "queued"}):
                    with self.subTest(name=job["name"], change=change), patch.dict(job, change):
                        self.assertEqual(1, release_gate.main())
            with patch.dict(result, {"total_count": 123}):
                self.assertEqual(1, release_gate.main())
            with patch.dict(result, {"jobs": result["jobs"] * 2, "total_count": 2 * result["total_count"]}):
                self.assertEqual(1, release_gate.main())

    def test_workflow_identity_revision_and_completion_must_match(self):
        for run in (self.components, self.terraform, self.coordinator):
            for change in ({"event": "push"}, {"head_sha": COMMIT}, {"path": ".github/workflows/other.yml"},
                           {"repository": {"id": 9}}, {"head_repository": {"id": 9}}, {"workflow_id": 9},
                           {"updated_at": at(31)}, {"status": "in_progress"}, {"conclusion": "failure"}):
                with self.subTest(id=run["id"], change=change), patch.dict(run, change):
                    self.assertEqual(1, release_gate.main())
        for change in ({"number": 19}, {"head": {"sha": TREE, "repo": self.repo}}):
            with self.subTest(change=change), patch.dict(self.link, change):
                self.assertEqual(1, release_gate.main())

    def test_pending_cancelled_or_unlinked_latest_runs_cannot_be_hidden(self):
        for name in ("component-tests.yml", "terraform-azure-plan.yml"):
            history_data = self.responses[history(name, HEAD)]
            run, = history_data["workflow_runs"]
            for change in ({"conclusion": "cancelled"}, {"status": "queued", "conclusion": None},
                           {"updated_at": at(31)}):
                newer = run | {"run_number": 13, "head_sha": MERGE} | change
                data = self.responses[history(name, MERGE)]
                with self.subTest(name=name, change=change), patch.dict(data, workflow_runs=[newer], total_count=1):
                    self.assertEqual(1, release_gate.main())
            for count in (0, 101):
                with patch.dict(history_data, {"workflow_runs": [], "total_count": count}):
                    self.assertEqual(1, release_gate.main())

    def test_a_success_status_is_not_evidence_without_the_exact_live_run_and_timing(self):
        for change in (
            {"creator": {"login": "maintainer", "type": "User"}},
            {"context": "other"}, {"state": "pending"}, {"description": f"PR 17 base {HEAD} merge {MERGE}"},
            {"target_url": URL + "/other"}, {"target_url": "https://example.org/actions/runs/1003"},
            {"created_at": at(24)}, {"created_at": at(29)},
        ):
            paired = {key: value for key, value in change.items() if key in ("description", "target_url")}
            with (self.subTest(change=change), patch.dict(self.statuses[0], change),
                  patch.dict(self.statuses[1], paired)):
                self.assertEqual(1, release_gate.main())
        for change in ({"run_attempt": 2}, {"head_branch": "other"}, {"id": 1002}):
            with self.subTest(change=change), patch.dict(self.coordinator, change):
                self.assertEqual(1, release_gate.main())
        for invalid in (REPORT.replace("PR 17", "PR 18"), REPORT.replace("1001.2", "1001.1"), REPORT.replace(HEAD, TREE)):
            with self.subTest(invalid=invalid), patch.dict(self.azure_jobs[-1], {"name": invalid}):
                self.assertEqual(1, release_gate.main())
        self.statuses.pop()
        self.assertEqual(1, release_gate.main())

    def test_status_change_while_checking_evidence_blocks_the_gate(self):
        self.open_pr()
        read = release_gate.api
        events = iter([self.statuses, [self.statuses[0] | {"state": "failure"}, *self.statuses]])
        with patch.object(release_gate, "api",
                          side_effect=lambda path: next(events) if "/statuses?" in path else read(path)):
            self.assertEqual(1, release_gate.main(["--pr", "17"]))

    def test_api_failure_is_redacted_and_blocks_the_gate(self):
        self.command.side_effect = subprocess.CalledProcessError(1, "gh", stderr="private error details")
        self.assertEqual(1, release_gate.main())
        self.assertNotIn("private error details", self.output.getvalue())

    def test_prerelease_and_stable_tags_have_the_same_gate_before_live_tests_and_publication(self):
        workflow = (Path(__file__).resolve().parents[1] / ".github/workflows/release.yml").read_text()
        self.assertIn('tags: ["v*"]', workflow)
        self.assertIn("statuses: read", workflow.split("\n  test:", 1)[0])
        self.assertIn("python3 -B build/release_gate.py", workflow)
        self.assertIn("needs: plan", workflow)
        self.assertIn("azure: true", workflow)
        self.assertIn("needs: [plan, verify-live]", workflow)
        self.assertIn("needs: [plan, pack, recheck]", workflow)
        self.assertEqual(2, workflow.count("python3 -B build/release_gate.py"))
        self.assertIn("needs: [plan, pack]", workflow)
