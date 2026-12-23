"""Check the manual synthetic handoff without Azure, GitHub or live test credentials."""

import hashlib
import os
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import azure_handoff as handoff
import azure_preflight as preflight


class PreflightTests(unittest.TestCase):
    def setUp(self):
        sha = "a" * 40
        self.enterContext(patch.dict(os.environ, GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="889549186",
                                     GITHUB_REPOSITORY_OWNER_ID="52351969", RUNNER_ENVIRONMENT="github-hosted",
                                     GITHUB_WORKFLOW_REF="late4dtrain/route66/.github/workflows/azure-preflight.yml@refs/heads/main",
                                     GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                                     GITHUB_RUN_ID="91", GITHUB_RUN_ATTEMPT="1", ORIGINAL_DEPLOYMENT="ci-91-1",
                                     GITHUB_SHA=sha, CANDIDATE_SHA=sha, GITHUB_WORKFLOW_SHA=sha))

    def test_rejects_wrong_context_before_exchange(self):
        for key, value in (("GITHUB_REPOSITORY", "fork/route66"), ("GITHUB_EVENT_NAME", "pull_request"),
                           ("GITHUB_REF", "refs/heads/other"), ("GITHUB_SHA", "b" * 40),
                           ("CANDIDATE_SHA", "b" * 40), ("GITHUB_REPOSITORY_ID", "123"),
                           ("GITHUB_WORKFLOW_REF", "late4dtrain/route66/.github/workflows/integration-tests.yml@refs/heads/main")):
            with self.subTest(key=key), patch.dict(os.environ, {key: value}), \
                    patch.object(handoff, "encrypt") as encrypt, patch.object(handoff, "decrypt") as decrypt:
                for operation in ("send", "receive"):
                    with self.assertRaises(ValueError):
                        preflight.run(operation)
                encrypt.assert_not_called()
                decrypt.assert_not_called()

    def test_receive_rejects_different_payload(self):
        packet = preflight.synthetic(preflight.utc())
        for change in (dict(version=1), dict(targets={}), dict(extra="unexpected")):
            with patch.object(handoff, "decrypt", return_value=packet | change), self.assertRaises(ValueError):
                preflight.run("receive")

    @unittest.skipUnless(shutil.which("age-keygen") and shutil.which("age"), "Install pinned age for the real round trip")
    def test_exchange_between_separate_runner_directories(self):
        receiver = Path(self.enterContext(tempfile.TemporaryDirectory()))
        sender = Path(self.enterContext(tempfile.TemporaryDirectory()))
        os.environ["RUNNER_TEMP"] = str(sender)
        handoff.setup()
        for source, target, kind in ((sender, receiver, "setup"), (receiver, sender, "recipient"),
                                     (sender, receiver, "envelope")):
            data = (source / handoff.name(kind)).read_bytes()
            for forbidden in (b"preflight-", b"AGE-SECRET", b"1.1.1.1", b"8.8.8.8"):
                self.assertNotIn(forbidden, data)
            if kind != "setup":
                self.assertTrue(data.startswith(b"age-encryption.org/v1"))
            incoming = target / "incoming" / kind
            incoming.mkdir(parents=True)
            (incoming / handoff.name(kind)).write_bytes(data)
            os.environ["RUNNER_TEMP"] = str(target)
            os.environ["ARTIFACT_DIGEST"] = "sha256:" + hashlib.sha256(data).hexdigest()
            if kind == "setup":
                handoff.prepare()
            elif kind == "recipient":
                handoff.validate_recipient()
                preflight.run("send")
            else:
                preflight.run("receive")
        self.assertFalse((sender / "identity").exists())
        self.assertFalse((receiver / "identity").exists())
