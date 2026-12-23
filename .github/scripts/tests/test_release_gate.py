import copy
import hashlib
import io
import json
import os
import subprocess
import tempfile
import textwrap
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
REPOSITORY = "late4dtrain/route66"
TITLE = f"PR 17 merge {MERGE}"
REQUIRED = ["test", "Containers (full)", "Containers (azure-sql)", "PR and main checks"]


def at(minute):
    return f"2026-01-01T10:{minute:02}:00Z"


def history(workflow, commit):
    return f"actions/workflows/{workflow}/runs?event=pull_request&head_sha={commit}&per_page=100"


class ReleaseGateTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_SHA": TAG, "GITHUB_REPOSITORY": REPOSITORY, "GITHUB_REPOSITORY_ID": "889549186",
            "GITHUB_REPOSITORY_OWNER_ID": "52351969", "GITHUB_EVENT_NAME": "push", "PUSH_SHA": COMMIT,
            "GITHUB_REF_TYPE": "tag", "GITHUB_REF_PROTECTED": "true", "RUNNER_ENVIRONMENT": "github-hosted",
            "GITHUB_WORKFLOW_REF": f"{REPOSITORY}/.github/workflows/release.yml@refs/tags/{TAG_NAME}",
            "GITHUB_REF_NAME": TAG_NAME, "GITHUB_REF": f"refs/tags/{TAG_NAME}",
            "GITHUB_ACTOR": "initiator", "GITHUB_ACTOR_ID": "71", "GITHUB_TRIGGERING_ACTOR": "initiator"
        }))
        os.environ.pop("GITHUB_OUTPUT", None)
        self.output = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.command = self.enterContext(patch("subprocess.run", side_effect=self.github))
        self.repo = {"id": 889549186}
        self.link = {"number": 17, "base": {"sha": BASE, "ref": "main", "repo": self.repo},
                     "head": {"sha": HEAD, "repo": self.repo}}
        self.pr = copy.deepcopy(self.link) | {
            "user": {"type": "User"}, "state": "closed", "draft": False, "merged": True, "merged_at": at(30),
            "mergeable": False, "merge_commit_sha": COMMIT
        }
        self.tested = {"sha": MERGE, "parents": [{"sha": BASE}, {"sha": HEAD}], "tree": {"sha": TREE}}
        self.merged = {"sha": COMMIT, "parents": [{"sha": BASE}], "tree": {"sha": TREE}}
        self.responses = {
            "collaborators/initiator/permission": dict(permission="admin", user=dict(login="initiator", id=71, type="User")),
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

    def test_release_and_rerun_require_current_admins_before_live_checks(self):
        initial = self.responses["collaborators/initiator/permission"]
        with patch.dict(initial, permission="write"):
            self.assertEqual(1, release_gate.main())
        for change in (dict(id=73), dict(login="different"), dict(type="Bot")):
            with self.subTest(change=change), patch.dict(initial["user"], change):
                self.assertEqual(1, release_gate.main())
        retry = dict(permission="write", user=dict(login="retry", id=72, type="User"))
        self.responses["collaborators/retry/permission"] = retry
        with patch.dict(os.environ, GITHUB_TRIGGERING_ACTOR="retry", GITHUB_RUN_ATTEMPT="2"):
            self.assertEqual(1, release_gate.main())
            retry["permission"] = "admin"
            self.assertEqual(0, release_gate.main())
            with patch.dict(initial, permission="maintain"):
                self.assertEqual(1, release_gate.main())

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
        with patch.dict(os.environ, GITHUB_SHA=COMMIT, GITHUB_REF=ref, GITHUB_REF_NAME=name,
                        GITHUB_WORKFLOW_REF=f"{REPOSITORY}/.github/workflows/release.yml@{ref}"):
            self.assertEqual(0, release_gate.main())
            self.responses[f"git/ref/tags/{name}"]["ref"] = f"refs/tags/{TAG_NAME}"
            self.assertEqual(1, release_gate.main())

    def test_wrong_event_or_replaced_annotated_target_blocks_release(self):
        for change in ({"GITHUB_REF": "refs/heads/main"}, {"GITHUB_REF_NAME": "v*"},
                       {"GITHUB_EVENT_NAME": "workflow_dispatch"}, {"GITHUB_REF_PROTECTED": "false"},
                       {"GITHUB_REF_TYPE": "branch"}, {"GITHUB_REPOSITORY_ID": "5"},
                       {"GITHUB_REPOSITORY_OWNER_ID": "10"}, {"GITHUB_WORKFLOW_REF": "other"},
                       {"RUNNER_ENVIRONMENT": "self-hosted"}, {"PUSH_SHA": BASE},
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
        workflows = Path(__file__).resolve().parents[3] / ".github/workflows"
        for name in ("component-tests.yml", "terraform-azure-plan.yml"):
            workflow = (workflows / name).read_text(encoding="utf-8")
            self.assertIn("format('PR {0} merge {1}', github.event.number, github.sha)", workflow)
        self.assertEqual(0, release_gate.main())
        self.assertNotIn("Azure", self.output.getvalue())

    def test_api_failure_is_redacted_and_blocks_the_gate(self):
        self.command.side_effect = subprocess.CalledProcessError(1, "gh", stderr="private error details")
        self.assertEqual(1, release_gate.main())
        self.assertNotIn("private error details", self.output.getvalue())

    def package_fixture(self):
        root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        directory = root / "packages"
        directory.mkdir()
        for suffix in ("nupkg", "snupkg"):
            (directory / f"Late4dTrain.Route66.Core.1.0.0-pre.1.{suffix}").write_bytes(suffix.encode())
        os.environ.update(GITHUB_OUTPUT=str(root / "output"), GITHUB_RUN_ATTEMPT="2", GITHUB_RUN_ID="90",
                          PLANNED_ATTEMPT="2", PLANNED_TAG_OBJECT=TAG, PLANNED_COMMIT=COMMIT, ARTIFACT_ID="31",
                          ARTIFACT_DIGEST="1" * 64, PACKAGE_IDS="Late4dTrain.Route66.Core")
        self.enterContext(patch.object(release_gate, "read_projects", return_value={"Late4dTrain.Route66.Core": {}}))
        self.verify = self.enterContext(patch.object(release_gate, "verify_packages"))
        self.artifact = dict(id=31, name="packages-1.0.0-pre.1-2", size_in_bytes=100, digest="sha256:" + "1" * 64,
                             expired=False, workflow_run=dict(id=90, head_sha=COMMIT))
        self.inventory = dict(total_count=1, artifacts=[self.artifact])
        self.responses["actions/runs/90/artifacts?name=packages-1.0.0-pre.1-2&per_page=2"] = self.inventory
        return directory

    def test_recheck_binds_the_original_tag_verified_upload_and_every_file(self):
        directory = self.package_fixture()
        self.assertEqual(0, release_gate.main(["--packages", str(directory)]))
        self.verify.assert_called_once_with(directory, {"Late4dTrain.Route66.Core": {}}, "1.0.0-pre.1")
        lines = "".join(f"{hashlib.sha256(path.read_bytes()).hexdigest()} *{path.name}\n"
                        for path in sorted(directory.iterdir()))
        expected = hashlib.sha256(lines.encode()).hexdigest()
        self.assertEqual(f"tag_object={TAG}\ninventory={expected}\n", Path(os.environ["GITHUB_OUTPUT"]).read_text())
        self.verify.side_effect = release_gate.ReleaseError("invalid package")
        self.assertEqual(1, release_gate.main(["--packages", str(directory)]))

    def test_recheck_rejects_replayed_or_ambiguous_package_evidence(self):
        directory = self.package_fixture()
        for values in (dict(PLANNED_TAG_OBJECT=HEAD), dict(PLANNED_COMMIT=BASE), dict(PLANNED_ATTEMPT="1"),
                       dict(ARTIFACT_ID=""), dict(ARTIFACT_DIGEST="2" * 64), dict(PACKAGE_IDS="unexpected")):
            with self.subTest(values=values), patch.dict(os.environ, values):
                self.assertEqual(1, release_gate.main(["--packages", str(directory)]))
        for values in (dict(id=32), dict(name="packages-1.0.0-pre.1-1"), dict(expired=True),
                       dict(digest="sha256:" + "2" * 64), dict(size_in_bytes=0),
                       dict(workflow_run=dict(id=91, head_sha=COMMIT)), dict(workflow_run=dict(id=90, head_sha=HEAD))):
            with self.subTest(values=values), patch.dict(self.artifact, values):
                self.assertEqual(1, release_gate.main(["--packages", str(directory)]))
        with patch.dict(self.inventory, total_count=2, artifacts=[self.artifact, self.artifact]):
            self.assertEqual(1, release_gate.main(["--packages", str(directory)]))
        self.verify.assert_not_called()
        self.assertFalse(Path(os.environ["GITHUB_OUTPUT"]).exists())

    def test_replacement_of_annotated_object_on_same_commit_between_gates_is_rejected(self):
        directory = self.package_fixture()
        os.environ["GITHUB_SHA"] = COMMIT
        self.responses[TAG_REF]["object"] = dict(type="commit", sha=COMMIT)
        self.assertEqual(1, release_gate.main(["--packages", str(directory)]))
        self.verify.assert_not_called()

    def test_prerelease_and_stable_tags_have_the_same_gate_before_live_tests_and_publication(self):
        workflow = (Path(__file__).resolve().parents[3] / ".github/workflows/release.yml").read_text()
        self.assertIn('tags: ["v*", "!v-oidc-proof-*"]', workflow)
        self.assertNotIn("statuses:", workflow)
        self.assertIn("needs: plan", workflow)
        self.assertIn("azure: true", workflow)
        self.assertIn("needs: [plan, verify-live]", workflow)
        self.assertIn("needs: [plan, pack, recheck]", workflow)
        self.assertEqual(2, workflow.count("python3 -B .github/scripts/release_gate.py"))
        self.assertIn("needs: [plan, pack]", workflow)
        self.assertIn("github.event.created && !github.event.deleted && !github.event.forced && github.ref_protected", workflow)
        self.assertIn("ROUTE66_AZURE_IDENTITIES: ${{ secrets.ROUTE66_AZURE_IDENTITIES }}", workflow)
        self.assertIn("AZURE_CLIENT_ID: ${{ secrets.AZURE_RELEASE_CLIENT_ID }}", workflow)
        self.assertIn(".github/scripts/release_gate.py --packages verified-packages", workflow)
        self.assertEqual(2, workflow.count("digest-mismatch: error"))
        self.assertEqual(2, workflow.count("artifact-ids: ${{ needs.pack.outputs.artifact_id }}"))
        publish = workflow.split("\n  publish:\n")[1]
        self.assertNotIn("actions/checkout", publish)
        self.assertLess(publish.index("sha256sum"), publish.index("NuGet/login"))
        self.assertLess(publish.index("git/ref/tags/"), publish.index("NuGet/login"))


@unittest.skipUnless(os.name == "posix", "Execute the Linux Actions shell on a POSIX runner")
class PublishFileTests(unittest.TestCase):
    def test_actual_publish_step_stops_modified_missing_extra_or_mistagged_packages(self):
        workflow = (Path(__file__).resolve().parents[3] / ".github/workflows/release.yml").read_text()
        check = workflow.split("      - name: Require the same package bytes", 1)[1].split("\n      - ", 1)[0]
        script = textwrap.dedent(check.split("        run: |\n", 1)[1])
        fake = 'gh() { printf "%s\\n" "$CURRENT"; }\n'
        root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        packages = root / "packages"
        packages.mkdir()
        env = dict(GITHUB_REF_NAME=TAG_NAME, GITHUB_REF=f"refs/tags/{TAG_NAME}", VERSION=TAG_NAME[1:],
                   GITHUB_REPOSITORY=REPOSITORY, GITHUB_REF_PROTECTED="true", TAG_OBJECT=TAG, CURRENT=TAG,
                   PACKAGE_IDS="Late4dTrain.Route66.Core", PATH=os.defpath)
        package = f"{env['PACKAGE_IDS']}.{env['VERSION']}"
        regular = packages / (package + ".nupkg")
        symbols = packages / (package + ".snupkg")
        regular.write_bytes(b"sample")
        symbols.write_bytes(b"symbols")
        with patch.dict(os.environ, GITHUB_RUN_ID="90", GITHUB_RUN_ATTEMPT="2", PLANNED_ATTEMPT="2",
                        PLANNED_COMMIT=COMMIT, ARTIFACT_ID="31", ARTIFACT_DIGEST="1" * 64, PACKAGE_IDS=env["PACKAGE_IDS"]), \
                patch.object(release_gate, "api", return_value=dict(total_count=1, artifacts=[dict(
                    id=31, name="packages-1.0.0-pre.1-2", size_in_bytes=100, digest="sha256:" + "1" * 64, expired=False)])), \
                patch.object(release_gate, "read_projects", return_value={env["PACKAGE_IDS"]: {}}), \
                patch.object(release_gate, "verify_packages"):
            env["INVENTORY"] = release_gate.package_evidence(packages, env["VERSION"], COMMIT)

        def accepted(**changes):
            result = subprocess.run(["bash", "-eo", "pipefail", "-c", fake + script], cwd=root, env=env | changes,
                                    capture_output=True, timeout=10)
            return result.returncode == 0

        self.assertTrue(accepted())
        self.assertFalse(accepted(CURRENT=HEAD))
        self.assertFalse(accepted(GITHUB_REF_PROTECTED="false"))
        self.assertFalse(accepted(VERSION="1.0.0"))
        self.assertFalse(accepted(INVENTORY=""))
        (packages / ".extra").touch()
        self.assertFalse(accepted())
        (packages / ".extra").unlink()
        regular.write_bytes(b"changed")
        self.assertFalse(accepted())
        regular.write_bytes(b"sample")
        symbols.unlink()
        self.assertFalse(accepted())
