import copy
import io
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import azure_pr


BASE, HEAD, MERGE, OTHER = (character * 40 for character in "abcd")
REPO = "example/route66"
RUN_URL = f"https://github.com/{REPO}/actions/runs/300"
AUTHOR = {"type": "User", "login": "Alice"}
REVIEWER = {"type": "User", "login": "bob"}


class AzurePullRequestTests(unittest.TestCase):
    def setUp(self):
        root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.event_path = root / "event.json"
        self.output = root / "output"
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_REPOSITORY": REPO, "GITHUB_REPOSITORY_ID": "100", "GITHUB_EVENT_NAME": "workflow_run",
            "GITHUB_EVENT_PATH": str(self.event_path), "GITHUB_OUTPUT": str(self.output),
            "GITHUB_SHA": BASE, "GITHUB_REF": "refs/heads/main", "GITHUB_RUN_ID": "300", "GITHUB_RUN_ATTEMPT": "1",
            "ROUTE66_AZURE_MAINTAINERS": "alice, Bob",
            "PR_NUMBER": "13", "HEAD_SHA": HEAD, "BASE_SHA": BASE, "CANDIDATE_SHA": MERGE,
        }))
        self.console = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch.object(azure_pr.subprocess, "run", side_effect=self.github))
        repo = {"id": 100, "full_name": REPO}
        self.link = {"number": 13, "id": 410, "head": {"repo": repo, "sha": HEAD},
                     "base": {"repo": repo, "sha": BASE, "ref": "main"}}
        self.workflow = {"id": 12, "path": ".github/workflows/component-tests.yml", "state": "active"}
        self.run = {
            "workflow_id": 12, "id": 200, "run_number": 9, "run_attempt": 2, "path": self.workflow["path"],
            "head_sha": HEAD, "event": "pull_request", "status": "completed", "conclusion": "success",
            "repository": repo, "head_repository": repo, "pull_requests": [self.link],
            "actor": AUTHOR, "triggering_actor": REVIEWER,
        }
        self.event = {"action": "completed", "repository": repo, "workflow_run": copy.deepcopy(self.run)}
        self.pr = copy.deepcopy(self.link) | {
            "state": "open", "mergeable": True, "merge_commit_sha": MERGE, "draft": False, "user": AUTHOR,
            "changed_files": 1,
        }
        self.merge = {"sha": MERGE, "parents": [{"sha": BASE}, {"sha": HEAD}]}
        self.runs = {"total_count": 1, "workflow_runs": [self.run]}
        self.files = [{"filename": "src/Core/Message.cs"}]
        self.reviews = []
        self.approval = {"state": "APPROVED", "user": REVIEWER, "commit_id": HEAD}
        self.pending = {"state": "pending", "target_url": RUN_URL, "context": "Route66 / Azure integration",
                        "description": f"PR 13 base {BASE} merge {MERGE}"}
        self.posts = []
        self.jobs = [dict(name=name, run_id=200, run_attempt=2, head_sha=HEAD, status="completed",
                          conclusion="success" if name != "fork-components" else "skipped")
                     for name in ("test", "Containers (full)", "Containers (azure-sql)", "fork-components")]
        self.statuses = {"sha": HEAD, "total_count": 0, "statuses": []}
        self.responses = {
            "actions/runs/200/attempts/2/jobs?per_page=100": {"total_count": 4, "jobs": self.jobs},
            "actions/workflows/component-tests.yml": self.workflow,
            "pulls/13": self.pr,
            f"git/commits/{MERGE}": self.merge,
            self.history(HEAD): self.runs,
            self.history(MERGE): {"total_count": 0, "workflow_runs": []},
            "pulls/13/files?per_page=100": [self.files],
            "pulls/13/reviews?per_page=100": [self.reviews],
            "git/ref/heads/main": {"object": {"sha": BASE}},
            f"commits/{HEAD}/status?per_page=100": self.statuses,
        }

    @staticmethod
    def history(commit):
        return f"actions/workflows/component-tests.yml/runs?event=pull_request&head_sha={commit}&per_page=100"

    def github(self, command, **kwargs):
        self.assertEqual(["gh", "api", "--method"], command[:3])
        self.assertTrue(kwargs["capture_output"])
        self.assertTrue(kwargs["check"])
        self.assertLessEqual(kwargs["timeout"], 60)
        method, path = command[3:5]
        self.assertTrue(path.startswith(f"repos/{REPO}/"))
        key = path.removeprefix(f"repos/{REPO}/")
        if method == "POST":
            self.assertEqual(f"statuses/{HEAD}", key)
            fields = dict(value.split("=", 1) for value in command[6::2])
            self.posts.append(fields)
            self.statuses.update(total_count=1, statuses=[fields])
            data = fields
        else:
            self.assertEqual("GET", method)
            if key not in self.responses:
                self.fail(f"Unexpected GitHub request {key}")
            data = self.responses[key]
            self.assertEqual(["--paginate", "--slurp"] if isinstance(data, list) else [], command[5:])
        return subprocess.CompletedProcess(command, 0, json.dumps(data).encode())

    def invoke(self, *args):
        self.output.write_text("")
        self.event_path.write_text(json.dumps(self.event))
        return azure_pr.main(args)

    def rejected(self):
        self.assertEqual(0, self.invoke("select"))
        self.assertEqual("eligible=false\n", self.output.read_text())
        self.assertEqual([], self.posts)

    def test_head_or_merge_run_tests_the_merge_and_posts_only_to_the_head(self):
        for commit in (HEAD, MERGE):
            with self.subTest(commit=commit):
                self.posts.clear()
                self.statuses.update(total_count=0, statuses=[])
                self.run["head_sha"] = self.event["workflow_run"]["head_sha"] = commit
                for job in self.jobs:
                    job["head_sha"] = commit
                self.responses[self.history(commit)] = self.runs
                self.responses[self.history(HEAD if commit == MERGE else MERGE)] = {"total_count": 0, "workflow_runs": []}
                self.assertEqual(0, self.invoke("select"))
                self.assertEqual(f"pr_number=13\nhead_sha={HEAD}\nbase_sha={BASE}\ncandidate_sha={MERGE}\neligible=true\n",
                                 self.output.read_text())
                self.assertEqual(0, self.invoke("status", "pending"))
                self.assertEqual(0, self.invoke("recheck"))
                self.assertEqual(0, self.invoke("status", "success"))
                self.assertEqual([self.pending, self.pending | {"state": "success"}], self.posts)

    def test_gate_requires_each_container_and_component_job_from_the_exact_attempt(self):
        for job in self.jobs[:3]:
            for change in (dict(name="other"), dict(status="queued"), dict(conclusion="skipped"),
                           dict(conclusion="failure"), dict(run_id=201), dict(run_attempt=1), dict(head_sha=OTHER)):
                with self.subTest(name=job["name"], change=change), patch.dict(job, change):
                    self.assertEqual(0, self.invoke("select"))
                    self.assertEqual("eligible=false\n", self.output.read_text())
        with patch.dict(self.jobs[-1], self.jobs[1]):
            self.assertEqual(0, self.invoke("select"))
            self.assertEqual("eligible=false\n", self.output.read_text())

    def test_requires_trusted_main_and_successful_unambiguous_component_event(self):
        trigger = self.event["workflow_run"]
        for target, changes in (
            (os.environ, [{"GITHUB_REF": "refs/heads/other"}, {"GITHUB_RUN_ATTEMPT": "2"},
                          {"GITHUB_EVENT_NAME": "workflow_dispatch"}, {"ROUTE66_AZURE_MAINTAINERS": ""},
                          {"GITHUB_REPOSITORY_ID": "200"}]),
            (self.workflow, [{"state": "disabled_manually"}, {"path": "fake.yml"}, {"id": 999}]),
            (self.event, [{"action": "requested"}, {"repository": {"id": 100, "full_name": "other/route66"}}]),
            (trigger, [{"event": "push"}, {"conclusion": "cancelled"}, {"status": "in_progress"},
                       {"run_attempt": 1}, {"id": 199}, {"head_sha": OTHER}, {"head_repository": {"id": 234}},
                       {"pull_requests": []}, {"pull_requests": [self.link, self.link]}]),
            (self.run, [{"workflow_id": 99}, {"path": "fake.yml"}, {"conclusion": "failure"},
                        {"actor": {"type": "User", "login": "other"}}, {"triggering_actor": AUTHOR | {"type": "Bot"}}]),
            (self.link, [{"id": 42}, {"number": 12}, {"base": self.link["base"] | {"sha": OTHER}},
                         {"head": self.link["head"] | {"repo": {"id": 102}}}]),
        ):
            for changeset in changes:
                with self.subTest(changeset=changeset), patch.dict(target, changeset):
                    self.rejected()

    def test_rejects_fork_bot_draft_or_changed_pr_and_inexact_merge(self):
        for change in (
            {"state": "closed"}, {"draft": True}, {"mergeable": False}, {"mergeable": None},
            {"user": AUTHOR | {"type": "Bot"}}, {"user": AUTHOR | {"login": "outsider"}},
            {"base": self.pr["base"] | {"ref": "next"}}, {"base": self.pr["base"] | {"sha": OTHER}},
            {"head": self.pr["head"] | {"sha": OTHER}}, {"head": self.pr["head"] | {"repo": {"id": 333}}},
        ):
            with self.subTest(change=change), patch.dict(self.pr, change):
                self.rejected()
        for parents in ([HEAD, BASE], [BASE, OTHER], [BASE, HEAD, OTHER], []):
            with self.subTest(parents=parents), patch.dict(self.merge, parents=[{"sha": s} for s in parents]):
                self.rejected()
        self.responses["git/ref/heads/main"]["object"]["sha"] = OTHER
        self.rejected()

    def test_no_duplicate_or_outdated_component_evidence(self):
        for data in ({"total_count": 2}, {"total_count": 0, "workflow_runs": []},
                     {"total_count": 2, "workflow_runs": [self.run, self.run]}):
            with self.subTest(data=data), patch.dict(self.runs, data):
                self.rejected()
        for change in ({"status": "queued"}, {"conclusion": "failure"}, {"conclusion": "cancelled"},
                       {"run_number": 8, "actor": AUTHOR | {"login": "outsider"}}):
            newer = self.run | {"id": 202, "run_number": 10, "head_sha": MERGE} | change
            with self.subTest(change=change), patch.dict(self.responses[self.history(MERGE)],
                                                         total_count=1, workflow_runs=[newer]):
                self.rejected()

    def test_file_pages_must_be_complete_and_belong_to_the_same_pr_revision(self):
        self.pr["changed_files"] = 2
        self.responses["pulls/13/files?per_page=100"].append([self.files[0]])
        self.rejected()
        self.responses["pulls/13/files?per_page=100"][1] = [{"filename": "deploy/main.tf"}]
        self.rejected()
        self.reviews.append(self.approval)

        def race(command, **kwargs):
            result = self.github(command, **kwargs)
            if "/reviews?" in command[4]:
                self.pr["head"]["sha"] = OTHER
            return result

        self.command.side_effect = race
        self.rejected()

    def test_unknown_build_inputs_and_renames_require_independent_current_review(self):
        for path in (".github/workflows/foo.yml", "build/helper.py", "deploy/main.tf", "src/X.csproj",
                     "src/Directory.Build.targets", "nuget.config", "packages.lock.json", "scripts/new-tool"):
            with self.subTest(path=path), patch.dict(self.files[0], filename=path):
                self.rejected()
        self.files[0]["previous_filename"] = "deploy/change.tf"
        self.rejected()
        for change in ({"user": AUTHOR}, {"user": REVIEWER | {"type": "Bot"}}, {"commit_id": OTHER},
                       {"state": "DISMISSED"}, {"state": "CHANGES_REQUESTED"}):
            with self.subTest(change=change):
                self.reviews[:] = [self.approval | change]
                self.rejected()
        self.reviews[:] = [self.approval, self.approval | {"state": "CHANGES_REQUESTED"}]
        self.rejected()
        self.reviews[:] = [self.approval, self.approval | {"state": "COMMENTED"}]
        self.assertEqual(0, self.invoke("select"))
        self.assertIn("eligible=true", self.output.read_text())
        self.pr["changed_files"] = 2
        self.rejected()

    def test_duplicate_or_active_candidate_skipped_but_cancelled_pending_can_be_retried(self):
        previous = self.pending | {"target_url": f"https://github.com/{REPO}/actions/runs/250"}
        self.statuses.update(total_count=1, statuses=[previous | {"state": "success"}])
        self.rejected()
        self.assertEqual(1, self.invoke("status", "pending"))
        self.statuses.update(statuses=[previous])
        self.responses["actions/runs/250"] = {"status": "in_progress"}
        self.rejected()
        self.responses["actions/runs/250"]["status"] = "completed"
        self.assertEqual(0, self.invoke("select"))
        self.assertIn("eligible=true", self.output.read_text())

    def test_blocked_only_reports_failure_on_current_same_repo_candidate_even_before_opt_in(self):
        with patch.dict(os.environ, ROUTE66_AZURE_MAINTAINERS=""):
            self.assertEqual(0, self.invoke("blocked"))
            self.assertEqual([self.pending | {"state": "failure"}], self.posts)
            self.posts.clear()
            for target, change in ((self.pr["head"], {"sha": OTHER}), (self.pr, {"state": "closed"}),
                                   (self.run, {"run_attempt": 3}), (self.pr["head"], {"repo": {"id": 666}})):
                with patch.dict(target, change):
                    self.assertEqual(1, self.invoke("blocked"))
                    self.assertEqual([], self.posts)

    def test_new_component_attempt_can_replace_older_live_success(self):
        self.statuses.update(total_count=1, statuses=[self.pending | {
            "state": "success", "created_at": "2026-01-01T00:00:00Z"}])
        self.event["workflow_run"]["run_started_at"] = "2026-01-01T00:00:01Z"
        self.assertEqual(0, self.invoke("select"))
        self.assertIn("eligible=true", self.output.read_text())
        self.assertEqual(0, self.invoke("status", "pending"))

    def test_require_this_coordinators_pending_status_even_on_failure(self):
        for previous in (self.pending | {"state": "success"}, self.pending | {"target_url": RUN_URL + "1"},
                         self.pending | {"description": "stale"}, self.pending | {"context": "other"}):
            with self.subTest(previous=previous), patch.dict(self.statuses, total_count=1, statuses=[previous]):
                self.assertEqual(1, self.invoke("recheck"))
                self.assertEqual(1, self.invoke("status", "success"))
                self.assertEqual(1, self.invoke("status", "failure"))
                self.assertEqual([], self.posts)

    def test_stale_before_spend_or_final_report_can_only_report_failure_on_original_head(self):
        self.statuses.update(total_count=1, statuses=[self.pending])
        for target, change in ((self.pr, {"state": "closed"}), (self.pr["head"], {"sha": OTHER}),
                               (os.environ, {"CANDIDATE_SHA": OTHER}), (self.run, {"run_attempt": 3})):
            with self.subTest(change=change), patch.dict(target, change):
                self.assertEqual(1, self.invoke("recheck"))
                self.assertEqual(1, self.invoke("status", "success"))
                self.assertEqual([], self.posts)
        self.pr["state"] = "closed"
        self.assertEqual(0, self.invoke("status", "failure"))
        self.assertEqual([self.pending | {"state": "failure"}], self.posts)

    def test_bad_metadata_and_api_errors_do_not_expose_values_or_post_a_status(self):
        for invalid in ({"HEAD_SHA": HEAD + "\neligible=true"}, {"PR_NUMBER": "../x"}, {"BASE_SHA": OTHER}):
            with self.subTest(invalid=invalid), patch.dict(os.environ, invalid):
                self.assertEqual(1, self.invoke("status", "pending"))
        self.event["workflow_run"]["pull_requests"][0]["head"]["sha"] = "sensitive data"
        self.assertEqual(1, self.invoke("select"))
        self.command.side_effect = subprocess.CalledProcessError(1, "gh", stderr="sensitive data")
        self.assertEqual(1, self.invoke("select"))
        self.assertNotIn("sensitive data", self.console.getvalue())
        self.assertEqual("", self.output.read_text())
        self.assertEqual([], self.posts)
