"""Check the manual synthetic handoff without Azure, GitHub or live test credentials."""

import hashlib
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import azure_handoff as handoff
import azure_preflight as preflight


class PreflightTests(unittest.TestCase):
    def setUp(self):
        sha = "a" * 40
        self.enterContext(patch.dict(os.environ, GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="123",
                                     GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                                     GITHUB_RUN_ID="91", GITHUB_RUN_ATTEMPT="1", ORIGINAL_DEPLOYMENT="ci-91-1",
                                     PR_NUMBER="0", GITHUB_SHA=sha, BASE_SHA=sha, HEAD_SHA=sha, CANDIDATE_SHA=sha))

    def test_rejects_wrong_context_before_exchange(self):
        for key, value in (("GITHUB_REPOSITORY", "fork/route66"), ("GITHUB_EVENT_NAME", "pull_request"),
                           ("GITHUB_REF", "refs/heads/other"), ("PR_NUMBER", "7"), ("GITHUB_SHA", "b" * 40),
                           ("BASE_SHA", "b" * 40), ("HEAD_SHA", "b" * 40), ("CANDIDATE_SHA", "b" * 40)):
            with self.subTest(key=key), patch.dict(os.environ, {key: value}), \
                    patch.object(handoff, "encrypt") as encrypt, patch.object(handoff, "decrypt") as decrypt:
                for operation in ("send", "receive"):
                    with self.assertRaises(ValueError):
                        preflight.run(operation)
                encrypt.assert_not_called()
                decrypt.assert_not_called()

    def test_receive_rejects_different_payload(self):
        packet = dict(namespace=preflight.NAMESPACE, account=preflight.ACCOUNT, credentials=preflight.MARKERS)
        for change in (dict(namespace="route66-tests-" + "1" * 20), dict(account="r66t" + "1" * 20),
                       dict(credentials=preflight.MARKERS | {"storage_connection_string": "unexpected"})):
            with patch.object(handoff, "decrypt", return_value=packet | change), self.assertRaises(ValueError):
                preflight.run("receive")

    @unittest.skipUnless(shutil.which("age-keygen") and shutil.which("age"), "Install pinned age for the real round trip")
    def test_exchange_between_separate_runner_directories(self):
        receiver = Path(self.enterContext(tempfile.TemporaryDirectory()))
        sender = Path(self.enterContext(tempfile.TemporaryDirectory()))
        os.environ["RUNNER_TEMP"] = str(receiver)
        handoff.prepare()
        for source, target, kind, operation in ((receiver, sender, "recipient", "send"),
                                                (sender, receiver, "envelope", "receive")):
            data = (source / handoff.name(kind)).read_bytes()
            self.assertNotIn(b"preflight-", data)
            (target / "incoming").mkdir()
            (target / "incoming" / handoff.name(kind)).write_bytes(data)
            os.environ["RUNNER_TEMP"] = str(target)
            os.environ["ARTIFACT_DIGEST"] = "sha256:" + hashlib.sha256(data).hexdigest()
            subprocess.run([sys.executable, "-B", preflight.__file__, operation], check=True, timeout=30)
        self.assertFalse((receiver / "identity").exists())
