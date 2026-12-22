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
TAG_NAME = "v1.0.0-pre.1"
TAG_REF = f"git/ref/tags/{TAG_NAME}"
REPOSITORY = "example/route66"
TITLE = f"PR 17 merge {MERGE}"
REQUIRED = ["test", "Containers (full)", "Containers (azure-sql)", "PR and main checks"]


def at(minute):
    return f"2026-01-01T10:{minute:02}:00Z"


def history(workflow, commit):
    return f"actions/workflows/{workflow}/runs?event=pull_request&head_sha={commit}&per_page=100"


class ReleaseGateTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_SHA": TAG, "GITHUB_REPOSITORY": REPOSITORY, "GITHUB_REPOSITORY_ID": "8",
            "GITHUB_REF_NAME": TAG_NAME, "GITHUB_REF": f"refs/tags/{TAG_NAME}"
        }))
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch("subprocess.run", side_effect=self.github))
        self.repo = {"id": 8}
        self.link = {"number": 17, "base": {"sha": BASE, "ref": "main", "repo": self.repo},
                     "head": {"sha": HEAD, "repo": self.repo}}
        self.pr = copy.deepcopy(self.link) | {
            "user": {"type": "User"}, "state": "closed", "draft": False, "merged": True, "merged_at": at(30),
            "mergeable": False, "merge_commit_sha": COMMIT
        }
        self.tested = {"sha": MERGE, "parents": [{"sha": BASE}, {"sha": HEAD}], "tree": {"sha": TREE}}
        self.merged = {"sha": COMMIT, "parents": [{"sha": BASE}], "tree": {"sha": TREE}}
        self.responses = {
            TAG_REF: {"ref": f"refs/tags/{TAG_NAME}", "object": {"type": "tag", "sha": TAG}},
            f"git/tags/{TAG}": {"sha": TAG, "tag": TAG_NAME, "object": {"type": "commit", "sha": COMMIT}},
            "pulls/17": self.pr, f"commits/{COMMIT}/pulls?per_page=100": [self.pr],
            f"git/commits/{MERGE}": self.tested, f"git/commits/{COMMIT}": self.merged,
            "git/ref/heads/main": {"object": {"sha": BASE}}
        }
        self.components = self.workflow(1, "component-tests.yml", REQUIRED)
        self.terraform = self.workflow(2, "terraform-azure-plan.yml", ["validate"])
        self.push = self.components | dict(id=1004, event="push", head_sha=COMMIT, head_branch="main",
                                           pull_requests=[], display_title="Component tests", updated_at=at(33))
        self.main_runs = dict(total_count=1, workflow_runs=[self.push])
        self.responses[f"actions/workflows/component-tests.yml/runs?event=push&branch=main&head_sha={COMMIT}&per_page=100"] = self.main_runs
        self.add_jobs(self.push, REQUIRED)
        self.checkout = COMMIT
        self.tagged = COMMIT

    def workflow(self, ident, filename, names):
        workflow = {"id": ident, "state": "active", "path": ".github/workflows/" + filename}
        run = {
            "workflow_id": ident, "id": 1000 + ident, "run_number": 12, "run_attempt": 2 if ident == 1 else 1,
            "event": "pull_request", "head_sha": HEAD, "display_title": TITLE, "actor": {"type": "User"},
            "head_branch": "feature/test", "path": workflow["path"],
            "status": "completed", "conclusion": "success", "updated_at": at(10),
            "repository": self.repo, "head_repository": self.repo, "pull_requests": [self.link],
        }
        self.responses["actions/workflows/" + filename] = workflow
        self.responses[history(filename, HEAD)] = {"total_count": 1, "workflow_runs": [run]}
        self.responses[history(filename, MERGE)] = {"total_count": 0, "workflow_runs": []}
        self.add_jobs(run, names)
        return run

    def add_jobs(self, run, names):
        jobs = [dict(run_id=run["id"], run_attempt=run["run_attempt"], head_sha=run["head_sha"], name=name,
                     status="completed", conclusion="success") for name in names]
        self.responses[f"actions/runs/{run['id']}/attempts/{run['run_attempt']}/jobs?per_page=100"] = {
            "total_count": len(jobs), "jobs": jobs
        }

    @property
    def pr_jobs(self):
        return self.responses["actions/runs/1001/attempts/2/jobs?per_page=100"]["jobs"]

    def github(self, command, **kwargs):
        self.assertTrue(kwargs["check"])
        self.assertTrue(kwargs["capture_output"])
        self.assertLessEqual(kwargs["timeout"], 60)
        if command[0] == "git":
            self.assertEqual(["git", "rev-parse", "HEAD"], command[:3])
            result = self.checkout
            if len(command) > 3:
                self.assertEqual(os.environ["GITHUB_SHA"] + "^{commit}", command[3])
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

    def test_exact_tagged_squash_or_merge_after_both_pr_workflows(self):
        self.assertEqual(0, release_gate.main())
        self.merged["parents"].append({"sha": HEAD})
        self.assertEqual(0, release_gate.main())
        # GitHub removes workflow PR links when the PR is merged.
        self.terraform["pull_requests"] = self.components["pull_requests"] = []
        self.assertEqual(0, release_gate.main())

    def test_lightweight_and_annotated_refs_must_resolve_to_the_event_and_checkout(self):
        with patch.dict(os.environ, GITHUB_SHA=COMMIT):
            # The event may already carry the peeled commit of an annotated tag.
            self.assertEqual(0, release_gate.main())
            self.responses[TAG_REF]["object"] = {"type": "commit", "sha": COMMIT}
            self.assertEqual(0, release_gate.main())
            self.responses[TAG_REF]["object"]["sha"] = BASE
            self.assertEqual(1, release_gate.main())
        # A replacement lightweight tag at the same commit must fail if the
        # original event identified an annotated object.
        self.responses[TAG_REF]["object"]["sha"] = COMMIT
        self.assertEqual(1, release_gate.main())

    def test_stable_tag_uses_the_same_live_ref_check(self):
        name = "v1.0.0"
        ref = f"refs/tags/{name}"
        self.responses[f"git/ref/tags/{name}"] = {"ref": ref, "object": {"type": "commit", "sha": COMMIT}}
        with patch.dict(os.environ, GITHUB_SHA=COMMIT, GITHUB_REF=ref, GITHUB_REF_NAME=name):
            self.assertEqual(0, release_gate.main())
            self.responses[f"git/ref/tags/{name}"]["ref"] = f"refs/tags/{TAG_NAME}"
            self.assertEqual(1, release_gate.main())

    def test_wrong_event_or_replaced_annotated_target_blocks_release(self):
        for change in ({"GITHUB_REF": "refs/heads/main"}, {"GITHUB_REF_NAME": "v*"},
                       {"GITHUB_REF_NAME": "v1.0.0"}, {"GITHUB_SHA": TREE}):
            with self.subTest(change=change), patch.dict(os.environ, change):
                self.assertEqual(1, release_gate.main())
        for change in ({"sha": BASE}, {"tag": "v1.0.0"}, {"object": {"type": "commit", "sha": BASE}},
                       {"object": {"type": "tree", "sha": COMMIT}}):
            with self.subTest(change=change), patch.dict(self.responses[f"git/tags/{TAG}"], change):
                self.assertEqual(1, release_gate.main())

    def test_ref_deletion_or_replacement_during_the_gate_blocks_release(self):
        read = release_gate.api
        replacement = {"ref": f"refs/tags/{TAG_NAME}", "object": {"type": "commit", "sha": COMMIT}}
        for last in (subprocess.CalledProcessError(1, "gh"), replacement):
            with self.subTest(last=last), patch.dict(os.environ, GITHUB_SHA=COMMIT):
                responses = iter([self.responses[TAG_REF], last])

                def fetch(path):
                    if path != TAG_REF:
                        return read(path)
                    value = next(responses)
                    if isinstance(value, Exception):
                        raise value
                    return value

                with patch.object(release_gate, "api", side_effect=fetch):
                    self.assertEqual(1, release_gate.main())

    def test_one_matching_pr_and_one_latest_main_run_are_required(self):
        with patch.dict(self.responses, {f"commits/{COMMIT}/pulls?per_page=100": [self.pr, self.pr]}):
            self.assertEqual(1, release_gate.main())
        same_number = self.push | dict(id=1005)
        with patch.dict(self.main_runs, workflow_runs=[self.push, same_number], total_count=2):
            self.assertEqual(1, release_gate.main())
        with patch.dict(self.push, head_repository={"id": 9}):
            self.assertEqual(1, release_gate.main())

    def test_rerunning_main_during_the_gate_blocks_release(self):
        read = release_gate.api
        changed = dict(total_count=1, workflow_runs=[self.push | dict(run_attempt=3)])
        events = iter([self.main_runs, changed])
        with patch.object(release_gate, "api",
                          side_effect=lambda path: next(events) if "?event=push" in path else read(path)):
            self.assertEqual(1, release_gate.main())

    def test_inactive_component_path_can_only_be_skipped(self):
        for run_id in (1001, 1004):
            jobs = self.responses[f"actions/runs/{run_id}/attempts/2/jobs?per_page=100"]
            other = jobs["jobs"][0] | dict(name="fork-components", conclusion="skipped")
            with patch.dict(jobs, jobs=[*jobs["jobs"], other], total_count=jobs["total_count"] + 1):
                self.assertEqual(0, release_gate.main())
                other["conclusion"] = "success"
                self.assertEqual(1, release_gate.main())

    def test_forks_require_the_isolated_job_even_when_github_drops_the_pr_link(self):
        fork = {"id": 31}
        self.pr["head"]["repo"] = self.link["head"]["repo"] = fork
        for run in (self.components, self.terraform):
            run.update(head_repository=fork, pull_requests=[])
        self.assertEqual(1, release_gate.main())
        self.pr_jobs[0]["name"] = "fork-components"
        self.assertEqual(0, release_gate.main())
        self.open_pr()
        self.assertEqual(0, release_gate.main(["--pr", "17"]))
        self.terraform["head_repository"] = self.repo
        self.assertEqual(1, release_gate.main(["--pr", "17"]))

    def test_later_runs_for_another_pr_with_the_same_head_do_not_supersede_this_pr(self):
        for workflow in ("component-tests.yml", "terraform-azure-plan.yml"):
            history_data = self.responses[history(workflow, HEAD)]
            run, = history_data["workflow_runs"]
            other = run | dict(run_number=13, conclusion="failure", display_title=f"PR 170 merge {TREE}",
                               pull_requests=[self.link | {"number": 170}])
            unlinked_fork = other | dict(run_number=14, pull_requests=[], head_repository={"id": 99})
            history_data.update(total_count=3, workflow_runs=[run, other, unlinked_fork])
        self.assertEqual(0, release_gate.main())
        self.open_pr()
        self.assertEqual(0, release_gate.main(["--pr", "17"]))

    def test_newer_failed_or_ambiguous_fork_attempt_cannot_be_ignored(self):
        fork = {"id": 31}
        self.pr["head"]["repo"] = self.link["head"]["repo"] = fork
        self.pr_jobs[0]["name"] = "fork-components"
        for run in (self.components, self.terraform):
            run.update(head_repository=fork, pull_requests=[])
        for title in (TITLE, f"PR 17 merge {TREE}", "missing merge SHA"):
            later = self.components | dict(run_number=13, conclusion="failure", display_title=title)
            with self.subTest(title=title), patch.dict(self.responses[history("component-tests.yml", HEAD)],
                                                     total_count=2, workflow_runs=[self.components, later]):
                self.assertEqual(1, release_gate.main())

    def test_bot_pr_author_or_event_actor_requires_the_isolated_job(self):
        for actor in (self.pr["user"], self.components["actor"]):
            with patch.dict(actor, type="Bot"):
                self.assertEqual(1, release_gate.main())
                with patch.dict(self.pr_jobs[0], name="fork-components"):
                    self.assertEqual(0, release_gate.main())
        with patch.dict(self.pr_jobs[0], name="fork-components"):
            self.assertEqual(1, release_gate.main())

    def test_run_titles_must_bind_both_workflows_to_the_same_pr_and_synthetic_merge(self):
        for workflow in (self.components, self.terraform):
            for title in ("ordinary title", f"PR 17 merge {MERGE} other", f"PR 18 merge {MERGE}",
                          f"PR 17 merge {HEAD[:-1]}"):
                with self.subTest(title=title), patch.dict(workflow, display_title=title):
                    self.assertEqual(1, release_gate.main())
        with patch.dict(self.terraform, display_title=f"PR 17 merge {TREE}"):
            self.assertEqual(1, release_gate.main())
        self.open_pr()
        for workflow in (self.components, self.terraform):
            with patch.dict(workflow, display_title=f"PR 17 merge {TREE}"):
                self.assertEqual(1, release_gate.main(["--pr", "17"]))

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
        for run in (self.components, self.terraform):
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

    def test_new_attempt_while_checking_evidence_blocks_the_gate(self):
        self.open_pr()
        read = release_gate.api
        path = history("component-tests.yml", HEAD)
        first = self.responses[path]
        changed = dict(total_count=1, workflow_runs=[self.components | dict(run_attempt=3)])
        events = iter([first, changed])
        with patch.object(release_gate, "api", side_effect=lambda key: next(events) if key == path else read(key)):
            self.assertEqual(1, release_gate.main(["--pr", "17"]))

    def test_azure_pr_status_is_unnecessary_but_both_run_name_bindings_are_required(self):
        workflows = Path(__file__).resolve().parents[1] / ".github/workflows"
        for name in ("component-tests.yml", "terraform-azure-plan.yml"):
            workflow = (workflows / name).read_text(encoding="utf-8")
            self.assertIn("format('PR {0} merge {1}', github.event.number, github.sha)", workflow)
        self.assertEqual(0, release_gate.main())
        self.assertNotIn("Azure", self.output.getvalue())

    def test_api_failure_is_redacted_and_blocks_the_gate(self):
        self.command.side_effect = subprocess.CalledProcessError(1, "gh", stderr="private error details")
        self.assertEqual(1, release_gate.main())
        self.assertNotIn("private error details", self.output.getvalue())

    def test_prerelease_and_stable_tags_have_the_same_gate_before_live_tests_and_publication(self):
        workflow = (Path(__file__).resolve().parents[1] / ".github/workflows/release.yml").read_text()
        self.assertIn('tags: ["v*"]', workflow)
        self.assertNotIn("statuses:", workflow)
        self.assertIn("needs: plan", workflow)
        self.assertIn("azure: true", workflow)
        self.assertIn("needs: [plan, verify-live]", workflow)
        self.assertIn("needs: [plan, pack, recheck]", workflow)
        self.assertEqual(2, workflow.count("python3 -B build/release_gate.py"))
        self.assertIn("needs: [plan, pack]", workflow)
