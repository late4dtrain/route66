"""No cloud logins. Exercise the real encryption tool when installed on the runner."""

import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import azure_handoff as handoff
from azure_preflight import synthetic


class HandoffTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.incoming = self.root / "incoming"
        self.incoming.mkdir()
        self.enterContext(patch.dict(os.environ, GITHUB_RUN_ID="91", GITHUB_RUN_ATTEMPT="1",
                                     GITHUB_REPOSITORY_ID="123", GITHUB_REPOSITORY="late4dtrain/route66",
                                     RUNNER_TEMP=temp.name, ORIGINAL_DEPLOYMENT="ci-91-1", PR_NUMBER="7", CANDIDATE_SHA="a" * 40,
                                     GITHUB_SHA="b" * 40, HEAD_SHA="c" * 40, BASE_SHA="b" * 40))

    def deliver(self, kind, data):
        path = self.incoming / handoff.name(kind)
        path.write_bytes(data)
        os.environ["ARTIFACT_DIGEST"] = "sha256:" + hashlib.sha256(data).hexdigest()
        return path

    def test_bound_metadata_and_exact_artifact_id_for_deletion(self):
        item = dict(name="route66-91-1-recipient", id=56, expired=False, size_in_bytes=500,
                    workflow_run={"id": 91}, digest="sha256:" + "1" * 64)
        with patch.object(handoff, "github") as api, patch.object(handoff, "capture") as delete:
            api.side_effect = [dict(total_count=1, artifacts=[item]), dict(total_count=0, artifacts=[]), dict(total_count=0, artifacts=[])]
            handoff.purge()
            delete.assert_called_once_with("gh", "api", "--method", "DELETE",
                                           "repos/late4dtrain/route66/actions/artifacts/56")
        for bad in (dict(name="route66-91-2-recipient"), dict(expired=True), dict(size_in_bytes=17000),
                    dict(id="other"), dict(digest=""), dict(workflow_run={"id": 92})):
            with patch.object(handoff, "github", return_value=dict(total_count=1, artifacts=[item | bad])):
                with self.assertRaises(ValueError):
                    handoff.artifact("recipient")

    def test_cleanup_retry_targets_original_attempt_and_cannot_start_a_new_exchange(self):
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"), patch.object(handoff, "github") as api, \
                patch.object(handoff, "capture") as delete:
            api.side_effect = [dict(total_count=0, artifacts=[]), dict(total_count=1, artifacts=[
                dict(name="route66-91-1-envelope", id=57, expired=False, size_in_bytes=800, digest="sha256:" + "1" * 64)]), dict(total_count=0, artifacts=[])]
            handoff.purge()
            self.assertEqual([c.args[0] for c in api.call_args_list],
                             [f"actions/runs/91/artifacts?name=route66-91-1-{kind}&per_page=2"
                              for kind in ("recipient", "envelope", "envelope")])
            delete.assert_called_once_with("gh", "api", "--method", "DELETE",
                                           "repos/late4dtrain/route66/actions/artifacts/57")
            with self.assertRaises(ValueError):
                handoff.prepare()
            self.assertEqual(handoff.name("recipient"), "route66-91-2-recipient")

    def test_cross_run_missing_and_future_cleanup_targets_are_rejected_before_lookup(self):
        for original in ("ci-92-1", "ci-91-2", "", "ci-91-0"):
            with patch.dict(os.environ, ORIGINAL_DEPLOYMENT=original), patch.object(handoff, "github") as api:
                with self.assertRaises(ValueError):
                    handoff.purge()
                api.assert_not_called()

    def test_rejects_duplicates_and_missing_artifacts(self):
        with patch.object(handoff, "github", return_value=dict(total_count=2, artifacts=[{}, {}])):
            with self.assertRaises(ValueError):
                handoff.artifact("recipient")
        with patch.object(handoff.time, "monotonic", side_effect=[0, 1501]):
            with self.assertRaises(TimeoutError):
                handoff.wait_for("envelope")

    def test_rejects_substitution_wrong_context_and_invalid_recipient(self):
        packet = dict(context=handoff.binding(), key="age1pq1" + "a" * 1952)
        path = self.deliver("recipient", json.dumps(packet).encode())
        self.assertEqual(handoff.public_key(), packet["key"])
        path.write_bytes(b"substitution")
        with self.assertRaises(ValueError):
            handoff.public_key()
        for bad in (dict(context={}), dict(key="-r other"), dict(other=True)):
            self.deliver("recipient", json.dumps(packet | bad).encode())
            with self.assertRaises(ValueError):
                handoff.public_key()

    def test_decryption_failure_discards_the_key(self):
        key = self.root / "identity"
        key.touch()
        self.deliver("envelope", b"invalid")
        with patch.object(handoff, "capture", side_effect=subprocess.CalledProcessError(1, "age")):
            with self.assertRaises(subprocess.CalledProcessError):
                handoff.decrypt()
        self.assertFalse(key.exists())

    def test_no_stale_or_cross_run_credentials(self):
        context = handoff.binding()
        now = handoff.utc()
        packet = dict(context=context, manifest=synthetic(now), expires=now + 300,
                      recipient=hashlib.sha256(b"synthetic").hexdigest())
        self.deliver("envelope", b"synthetic")
        for bad in (dict(expires=now), dict(expires=now + 900), dict(context=context | dict(HEAD_SHA="d" * 40)),
                    dict(context=context | dict(GITHUB_RUN_ATTEMPT="2")), dict(recipient="other"), dict(credentials={})):
            with patch.object(handoff, "capture", side_effect=[b"synthetic", json.dumps(packet | bad)]):
                with self.assertRaises(ValueError):
                    handoff.decrypt()

    def test_unconfirmed_artifact_deletion_blocks_the_live_gate(self):
        with patch.object(handoff, "artifact", return_value={"id": 5}), patch.object(handoff, "capture"):
            with self.assertRaises(ValueError):
                handoff.purge()

    @unittest.skipUnless(shutil.which("age-keygen") and shutil.which("age"), "Install pinned age for the real round trip")
    def test_ephemeral_key_round_trip(self):
        handoff.prepare()
        path = self.root / handoff.name("recipient")
        key = self.deliver("recipient", path.read_bytes())
        self.assertNotIn(b"AGE-SECRET", key.read_bytes())
        handoff.validate_recipient()
        manifest = synthetic(handoff.utc())
        handoff.encrypt(dict(deployment="ci-91-1", candidate="a" * 40, expires=handoff.utc() + 600), manifest)
        key.unlink()
        data = (self.root / handoff.name("envelope")).read_bytes()
        self.assertNotIn(b"preflight-marker", data)
        self.deliver("envelope", data)
        self.assertEqual(handoff.decrypt(), manifest)
        with self.assertRaises(subprocess.CalledProcessError):
            handoff.decrypt()
        self.assertFalse((self.root / "identity").exists())

    def test_close_or_change_stops_the_live_test(self):
        with patch.object(handoff, "current", side_effect=[True, False]), patch.object(subprocess, "Popen") as popen:
            child = popen.return_value.__enter__.return_value
            child.poll.return_value = None
            child.wait.side_effect = [subprocess.TimeoutExpired("suite", 45), 0]
            with patch.dict(os.environ, GH_TOKEN="synthetic"):
                with self.assertRaises(ValueError):
                    handoff.monitor()
            self.assertNotIn("GH_TOKEN", popen.call_args.kwargs["env"])
            child.terminate.assert_called_once()


if __name__ == "__main__":
    unittest.main()
