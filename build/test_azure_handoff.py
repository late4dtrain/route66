"""Offline validation of the three run-bound artifacts and ephemeral runner observations."""

import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import call, patch

import azure_handoff as handoff
from azure_preflight import synthetic
from azure_scope import timestamp


class HandoffTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.enterContext(patch.dict(os.environ, GITHUB_RUN_ID="91", GITHUB_RUN_ATTEMPT="1",
                                     GITHUB_REPOSITORY_ID="889549186", GITHUB_REPOSITORY="late4dtrain/route66",
                                     GITHUB_REPOSITORY_OWNER_ID="52351969", RUNNER_ENVIRONMENT="github-hosted",
                                     GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch",
                                     GITHUB_WORKFLOW_REF="late4dtrain/route66/.github/workflows/integration-tests.yml@refs/heads/main",
                                     RUNNER_TEMP=str(self.root), ORIGINAL_DEPLOYMENT="ci-91-1", CANDIDATE_SHA="a" * 40,
                                     GITHUB_SHA="a" * 40, GITHUB_WORKFLOW_SHA="a" * 40))
        self.enterContext(patch.object(handoff.time, "sleep"))
        self.now = handoff.utc()
        self.enterContext(patch.object(handoff, "utc", return_value=self.now))

    def deliver(self, kind, data):
        path = self.root / "incoming" / kind / handoff.name(kind)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        os.environ["ARTIFACT_DIGEST"] = "sha256:" + hashlib.sha256(data).hexdigest()
        return path

    def item(self, kind, number=56):
        return dict(name=f"route66-91-1-{kind}", id=number, expired=False, size_in_bytes=500,
                    workflow_run={"id": 91}, digest="sha256:" + "1" * 64,
                    created_at=timestamp(self.now - 5), expires_at=timestamp(self.now + 600))

    def test_bound_metadata_and_exact_artifact_id_for_download(self):
        item = self.item("recipient")
        with patch.object(handoff, "github", return_value=dict(total_count=1, artifacts=[item])):
            self.assertEqual(handoff.artifact("recipient"), item)
        for bad in (dict(name="route66-91-2-recipient"), dict(expired=True), dict(size_in_bytes=17000),
                    dict(size_in_bytes=0), dict(id="other"), dict(digest=""), dict(workflow_run={"id": 92}),
                    dict(created_at=timestamp(self.now + 90)), dict(created_at=timestamp(self.now - 421)),
                    dict(expires_at=timestamp(self.now)), dict(created_at="2026-12-02T00:00:00")):
            with self.subTest(change=bad), patch.object(handoff, "github", return_value=dict(
                    total_count=1, artifacts=[item | bad])), self.assertRaises(ValueError):
                handoff.artifact("recipient")

    def test_lookup_waits_for_a_complete_listing_and_digest_before_download(self):
        item = self.item("envelope")
        complete = dict(total_count=1, artifacts=[item])
        output = self.root / "output"
        with patch.dict(os.environ, GITHUB_OUTPUT=str(output)), patch.object(handoff, "github", side_effect=[
                OSError(), dict(total_count=1, artifacts=[]), dict(total_count=1, artifacts=[item | dict(digest=None)]),
                dict(total_count=1, artifacts=[item | dict(size_in_bytes=0)]), complete]):
            handoff.wait_for("envelope")
        self.assertEqual(output.read_text(), f"id=56\ndigest={item['digest']}\n")

    def test_lookup_never_accepts_ambiguous_cross_run_or_permanently_incomplete_metadata(self):
        item = self.item("envelope")
        for response, calls in ((dict(total_count=2, artifacts=[item]), 1),
                                (dict(total_count=1, artifacts=[item | dict(workflow_run={"id": 92})]), 1),
                                (dict(total_count=1, artifacts=[item | dict(digest="wrong")]), 1),
                                (dict(total_count=1, artifacts=[]), 5)):
            with patch.object(handoff, "github", return_value=response) as api, self.assertRaises(ValueError):
                handoff.lookup("envelope")
            self.assertEqual(api.call_count, calls)

    def test_cleanup_retry_removes_all_three_original_artifacts_and_cannot_restart_exchange(self):
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"), patch.object(handoff, "github") as api, \
                patch.object(handoff, "capture") as delete:
            kinds = ("setup", "recipient", "envelope")
            api.side_effect = [reply for i, kind in enumerate(kinds) for reply in (
                dict(total_count=1, artifacts=[self.item(kind, 56 + i) | dict(created_at=timestamp(self.now - 3600))]),
                dict(total_count=0, artifacts=[]))]
            handoff.purge()
            self.assertEqual([c.args[0] for c in api.call_args_list],
                             [f"actions/runs/91/artifacts?name=route66-91-1-{kind}&per_page=2"
                              for kind in kinds for _ in range(2)])
            self.assertEqual(delete.call_args_list, [call("gh", "api", "--method", "DELETE",
                                                         f"repos/late4dtrain/route66/actions/artifacts/{i}")
                                                     for i in (56, 57, 58)])
            with self.assertRaises(ValueError):
                handoff.setup()
            self.assertEqual(handoff.name("recipient"), "route66-91-2-recipient")

    def test_cross_run_missing_and_future_cleanup_targets_are_rejected_before_lookup(self):
        for original in ("ci-92-1", "ci-91-2", "", "ci-91-0"):
            with patch.dict(os.environ, ORIGINAL_DEPLOYMENT=original), patch.object(handoff, "github") as api:
                with self.assertRaises(ValueError):
                    handoff.purge()
                api.assert_not_called()

    def test_full_retry_reconciles_interrupted_attempts_and_requires_verified_absence(self):
        for old_remaining in (None, {"id": 55}, OSError("unconfirmed")):
            with self.subTest(previous=old_remaining), patch.dict(os.environ, GITHUB_RUN_ATTEMPT="3",
                    ORIGINAL_DEPLOYMENT="ci-91-3"), patch.object(handoff, "artifact") as find, \
                    patch.object(handoff, "capture") as remove:
                find.side_effect = [{"id": 55}, *([old_remaining] * (1 if old_remaining is None else 5)), *([None] * 7), {"id": 56}, None]
                if old_remaining is None:
                    handoff.purge(all_attempts=True)
                else:
                    with self.assertRaises(ValueError):
                        handoff.purge(all_attempts=True)
                self.assertEqual([c.args[-1] for c in remove.call_args_list],
                                 [f"repos/late4dtrain/route66/actions/artifacts/{i}" for i in (55, 56)])
                self.assertEqual(find.call_args_list, [call("setup", "1")] * (1 if old_remaining is None else 5) + [
                    call(kind, attempt) for attempt in ("1", "2", "3") for kind in ("setup", "recipient", "envelope")
                ] + [call("envelope", "3")])

    def test_unconfirmed_artifact_deletion_still_attempts_the_other_two_and_fails(self):
        with patch.object(handoff, "artifact", side_effect=[{"id": 5}] * 6 + [{"id": 6}, None, None]) as find, \
                patch.object(handoff, "capture") as remove, self.assertRaises(ValueError):
            handoff.purge()
        self.assertEqual([c.args[0] for c in find.call_args_list], ["setup"] * 6 + ["recipient", "recipient", "envelope"])
        self.assertEqual(remove.call_count, 2)

    def test_delayed_visibility_and_lost_delete_response_need_confirmed_absence(self):
        item = {"id": 55}
        with patch.object(handoff, "artifact", side_effect=[item, item, OSError(), None]), \
                patch.object(handoff, "capture", side_effect=OSError()) as delete:
            handoff.remove_artifact("setup", "1")
            delete.assert_called_once()

    def test_replacement_is_never_deleted_or_treated_as_absent(self):
        with patch.object(handoff, "artifact", side_effect=[{"id": 55}, {"id": 56}, None]), \
                patch.object(handoff, "capture") as delete, self.assertRaises(ValueError):
            handoff.remove_artifact("recipient", "1")
        delete.assert_called_once()

    def test_rejects_duplicates_and_missing_artifacts(self):
        for kind in ("setup", "recipient", "envelope"):
            with patch.object(handoff, "github", return_value=dict(total_count=2, artifacts=[{}, {}])):
                with self.assertRaises(ValueError):
                    handoff.artifact(kind)
            with patch.object(handoff.time, "monotonic", side_effect=[0, 1501]):
                with self.assertRaises(TimeoutError):
                    handoff.wait_for(kind)

    def test_stops_waiting_for_a_failed_provisioner_in_the_current_attempt(self):
        for job_name in ("provision / main", "test / provision / release"):
            for conclusion in ("failure", "cancelled", "timed_out"):
                job = dict(name=job_name, run_id=91, run_attempt=1, status="completed", conclusion=conclusion)
                with self.subTest(job=job_name, conclusion=conclusion), \
                        patch.object(handoff, "artifact", return_value=None), \
                        patch.object(handoff, "github", return_value={"jobs": [job]}) as api, \
                        patch.object(handoff.time, "sleep", side_effect=AssertionError), \
                        self.assertRaises(handoff.ProvisioningFailed):
                    handoff.wait_for("envelope")
                api.assert_called_once_with("actions/runs/91/attempts/1/jobs?per_page=100")

    def test_job_status_cannot_replace_an_artifact_or_cancel_an_unrelated_attempt(self):
        job = dict(name="provision / main", run_id=91, run_attempt=1, status="completed", conclusion="failure")
        for change in (dict(name="cleanup / main"), dict(run_attempt=2), dict(run_id=92),
                       dict(status="in_progress"), dict(conclusion="skipped"), dict(conclusion="success")):
            with self.subTest(change=change), patch.object(handoff, "github", return_value={"jobs": [job | change]}):
                self.assertFalse(handoff.provisioning_failed())

    def test_optional_status_failure_does_not_block_a_valid_handoff(self):
        output = self.root / "output"
        with patch.dict(os.environ, GITHUB_OUTPUT=str(output)), \
                patch.object(handoff, "github", side_effect=subprocess.CalledProcessError(1, "gh")) as api, \
                patch.object(handoff, "artifact", side_effect=[None, self.item("envelope")]), \
                patch.object(handoff.time, "sleep") as sleep:
            handoff.wait_for("envelope")
        api.assert_called_once()
        sleep.assert_called_once_with(12)
        self.assertIn("id=56", output.read_text())

    def test_preflight_waits_only_for_its_synthetic_artifact(self):
        with patch.dict(os.environ, GITHUB_WORKFLOW_REF="late4dtrain/route66/.github/workflows/azure-preflight.yml@refs/heads/main",
                        GITHUB_OUTPUT=str(self.root / "output")), \
                patch.object(handoff, "github") as api, patch.object(handoff.time, "sleep"), \
                patch.object(handoff, "artifact", side_effect=[None, self.item("envelope")]):
            handoff.wait_for("envelope")
        api.assert_not_called()

    def test_trusted_manual_or_release_caller_only(self):
        for changes in (dict(GITHUB_REPOSITORY_OWNER_ID="9"), dict(GITHUB_REPOSITORY_ID="8"),
                        dict(GITHUB_EVENT_NAME="pull_request"), dict(GITHUB_REF="refs/heads/feature"),
                        dict(GITHUB_WORKFLOW_REF="other"), dict(GITHUB_WORKFLOW_SHA="d" * 40),
                        dict(RUNNER_ENVIRONMENT="self-hosted"), dict(CANDIDATE_SHA="d" * 40)):
            with self.subTest(changes=changes), patch.dict(os.environ, changes), self.assertRaises(ValueError):
                handoff.binding()
        for tag in ("v1.0.0-pre.1", "v1.0.0"):
            ref = "refs/tags/" + tag
            with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF=ref,
                            GITHUB_WORKFLOW_REF=f"late4dtrain/route66/.github/workflows/release.yml@{ref}"):
                self.assertEqual(ref, handoff.binding()["GITHUB_REF"])

    def test_rejects_substitution_extra_file_and_unsafe_public_keys(self):
        path = self.deliver("setup", b"setup")
        self.assertEqual(handoff.read("setup"), b"setup")
        path.write_bytes(b"substitution")
        with self.assertRaises(ValueError):
            handoff.read("setup")
        self.deliver("setup", b"setup")
        (path.parent / "extra").touch()
        with self.assertRaises(ValueError):
            handoff.read("setup")
        for invalid in ("-r other", "age1pq1", "a" * 1952, ""):
            with self.assertRaises(ValueError):
                handoff.public_key(invalid)

    def test_duplicate_setup_has_no_overwrite_path(self):
        handoff.send("setup", dict(key="marker"))
        with self.assertRaises(FileExistsError):
            handoff.send("setup", dict(key="replacement"))
        self.assertEqual(json.loads((self.root / handoff.name("setup")).read_bytes())["key"], "marker")

    def test_request_is_bound_to_setup_identity_context_time_direction_and_one_recipient(self):
        (self.root / handoff.name("setup")).write_bytes(b"setup")
        packet = dict(setup=handoff.digest(b"setup"), key="age1pq1" + "a" * 1952, kind="recipient",
                      context=handoff.binding(), issued=self.now, expires=self.now + 1000)
        self.deliver("recipient", b"encrypted")
        with patch.object(handoff, "capture", return_value=json.dumps(packet)):
            self.assertEqual(handoff.request(initial=True), packet)
        for change in (dict(key="-r other"), dict(setup="other"), dict(kind="envelope"),
                       dict(context={}), dict(issued=self.now - 421), dict(expires=self.now),
                       dict(issued=self.now + 16), dict(expires=self.now + 1501), dict(extra=True),
                       dict(ipv4="1.1.1.1")):
            with self.subTest(change=change), patch.object(handoff, "capture", return_value=json.dumps(packet | change)), \
                    self.assertRaises(ValueError):
                handoff.request(initial=True)

    def test_decryption_failure_discards_the_key(self):
        handoff.identity().touch()
        self.deliver("envelope", b"invalid")
        with patch.object(handoff, "capture", side_effect=subprocess.CalledProcessError(1, "age")):
            with self.assertRaises(subprocess.CalledProcessError):
                handoff.decrypt()
        self.assertFalse(handoff.identity().exists())

    def test_no_stale_cross_run_or_readdressed_credentials(self):
        (self.root / handoff.name("recipient")).write_bytes(b"request")
        observation = dict(context=handoff.binding(), kind="recipient", issued=self.now - 120,
                           expires=self.now + 500, setup="digest", key="key")
        packet = dict(context=handoff.binding(), kind="envelope", manifest=synthetic(self.now), issued=self.now,
                      expires=self.now + 300, request=handoff.digest(b"request"))
        self.deliver("envelope", b"synthetic")
        for bad in (dict(expires=self.now), dict(expires=self.now + 900), dict(kind="setup"), dict(ipv4="8.8.8.8"),
                    dict(context=packet["context"] | dict(CANDIDATE_SHA="d" * 40)),
                    dict(context=packet["context"] | dict(GITHUB_RUN_ATTEMPT="2")), dict(request="other"),
                    dict(credentials={}), dict(manifest=dict(packet["manifest"], targets={}))):
            with self.subTest(changes=bad), patch.object(handoff, "capture", side_effect=[
                    json.dumps(packet | bad), json.dumps(observation)]), self.assertRaises(ValueError):
                handoff.decrypt()

    @unittest.skipUnless(shutil.which("age-keygen") and shutil.which("age"), "Install pinned age for the real round trip")
    def test_encrypted_deferral_stops_the_matching_test_runner_without_grants(self):
        setup = self.root
        test = Path(self.enterContext(tempfile.TemporaryDirectory()))

        def transfer(source, target, kind):
            self.root = target
            os.environ["RUNNER_TEMP"] = str(target)
            return self.deliver(kind, (source / handoff.name(kind)).read_bytes())

        handoff.setup()
        transfer(setup, test, "setup")
        handoff.prepare()
        transfer(test, setup, "recipient")
        handoff.defer()
        envelope = transfer(setup, test, "envelope")
        self.assertTrue(envelope.read_bytes().startswith(b"age-encryption.org/v1"))
        self.assertNotIn(b"1.1.1.1", envelope.read_bytes())
        with patch("run_live_tests.run") as run, \
                patch.object(handoff, "validate_manifest") as grant, self.assertRaises(handoff.Deferred):
            handoff.execute()
        run.assert_not_called()
        grant.assert_not_called()
        self.assertFalse((setup / "identity").exists())
        self.assertFalse((test / "identity").exists())


if __name__ == "__main__":
    unittest.main()
