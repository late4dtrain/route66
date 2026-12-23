import hashlib
import os
from pathlib import Path
import subprocess
import textwrap
import unittest
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

import state_probe


SUBSCRIPTION = "abcdef01-1111-2222-3333-444444444444"
RUN = "ci-123-1"
BLOB = f"route66/{SUBSCRIPTION}/probes/{RUN}.txt"
ETAG = '"probe-1"'
DENIED = (403, "AuthorizationPermissionMismatch", None, b"")


class StateProbeTests(unittest.TestCase):
    def test_approved_principal_and_storage_scope_are_checked_before_any_blob_request(self):
        principal = "12345678-9999-8888-7777-666666666666"
        review = state_probe.review_bytes(subscription_id=SUBSCRIPTION, principal_id=principal,
                                          resource_group="state-group", storage_account="stateaccount",
                                          container="shared-state")
        env = dict(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/heads/main",
                   GITHUB_REF_PROTECTED="true", RUNNER_ENVIRONMENT="github-hosted",
                   GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="889549186",
                   GITHUB_REPOSITORY_OWNER_ID="52351969", GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1",
                   ARM_SUBSCRIPTION_ID=SUBSCRIPTION, ARM_CLIENT_ID=SUBSCRIPTION, ARM_TENANT_ID=SUBSCRIPTION,
                   TERRAFORM_STATE_RESOURCE_GROUP_NAME="state-group", TERRAFORM_STATE_STORAGE_ACCOUNT_NAME="stateaccount",
                   TERRAFORM_STATE_CONTAINER_NAME="shared-state", REVIEW_SHA256=hashlib.sha256(review).hexdigest())
        self.enterContext(patch.dict(os.environ, env, clear=True))
        self.enterContext(patch.object(state_probe, "capture", return_value=b'{"accessToken":"synthetic"}'))
        self.enterContext(patch.object(state_probe, "validate_grant"))
        probe = self.enterContext(patch.object(state_probe, "probe"))
        identity = dict(oid=principal, exp=123)
        self.enterContext(patch.object(state_probe, "claims", return_value=identity))
        for change in (dict(REVIEW_SHA256="a" * 64), dict(TERRAFORM_STATE_CONTAINER_NAME="other"),
                       dict(GITHUB_RUN_ATTEMPT="2"), dict(GITHUB_REF="refs/heads/topic")):
            with self.subTest(change=change), patch.dict(os.environ, change), self.assertRaises(ValueError):
                state_probe.main()
        with patch.dict(identity, oid="11111111-2222-3333-4444-555555555555"), self.assertRaises(ValueError):
            state_probe.main()
        with patch.dict(os.environ, DRILL_SHA256="../unsafe"), self.assertRaises(ValueError):
            state_probe.main()
        probe.assert_not_called()
        state_probe.main()
        probe.assert_called_once()
        with patch.dict(os.environ, DRILL_SHA256="d" * 64), patch("state_drill.run_drill") as drill:
            state_probe.main()
            self.assertEqual(drill.call_args.args[:4], (SUBSCRIPTION, RUN, "shared-state", "d" * 64))
        with patch.dict(os.environ, PROVISIONER="AZURE_RELEASE_CLIENT_ID", GITHUB_REF="refs/tags/v-oidc-proof-1"):
            with self.assertRaises(ValueError):
                state_probe.require_state_context()
            with patch.dict(os.environ, DRILL_SHA256="d" * 64):
                state_probe.require_state_context()
                for ref in ("refs/heads/main", "refs/tags/v0.0.1-pre.1", "refs/tags/v-oidc-proof-0"):
                    with patch.dict(os.environ, GITHUB_REF=ref), self.assertRaises(ValueError):
                        state_probe.require_state_context()

    @unittest.skipUnless(os.name == "posix", "Exercise the hosted Bash admission step on Linux")
    def test_workflow_rejects_unsafe_dispatches_before_login(self):
        path = Path(__file__).resolve().parents[3] / ".github/workflows/azure-state-check.yml"
        workflow = path.read_text(encoding="utf-8")
        script = textwrap.dedent(workflow.split("        run: |\n", 1)[1].split("\n      - uses:", 1)[0])
        self.assertLess(workflow.index("run: |"), workflow.index("uses: azure/login@"))
        env = dict(GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="889549186",
                   GITHUB_REPOSITORY_OWNER_ID="52351969", GITHUB_REF="refs/heads/main",
                   GITHUB_REF_PROTECTED="true", GITHUB_SHA="a" * 40, GITHUB_RUN_ATTEMPT="1",
                   PROVISIONER="AZURE_CLIENT_ID", GITHUB_EVENT_NAME="workflow_dispatch",
                   REVIEW_SHA256="b" * 64, DRILL_SHA256="", CONFIRM="true", LIVE="")
        valid_drill = dict(DRILL_SHA256="c" * 64)
        proof = dict(GITHUB_REF="refs/tags/v-oidc-proof-1", PROVISIONER="AZURE_RELEASE_CLIENT_ID")
        self.assertLess(workflow.index("check_release_actors()"), workflow.index("uses: azure/login@"))
        for change in ({}, valid_drill, dict(GITHUB_REF="refs/heads/pr"), dict(CONFIRM="false"), dict(LIVE="true"),
                       proof, proof | valid_drill, proof | valid_drill | dict(GITHUB_REF="refs/tags/v1.0.0"),
                       proof | valid_drill | dict(PROVISIONER="AZURE_CLIENT_ID"), dict(GITHUB_EVENT_NAME="push"),
                       dict(DRILL_SHA256="../bad"), dict(DRILL_SHA256="A" * 64),
                       dict(GITHUB_SHA="c" * 40), dict(REVIEW_SHA256=""), dict(GITHUB_RUN_ATTEMPT="2"),
                       dict(GITHUB_REPOSITORY_ID="123"), dict(GITHUB_REF_PROTECTED="false")):
            with self.subTest(change=change):
                result = subprocess.run(["bash", "-c", "gh() { echo " + "a" * 40 + "; }\n" + script],
                                        env=env | change, timeout=5, capture_output=True)
                self.assertEqual(change in ({}, valid_drill, proof | valid_drill), result.returncode == 0)

    def exercise(self, *, deletion=DENIED, outside=DENIED, listed=BLOB, marker="", content=None, version=ETAG):
        calls, prefixes, blob = set(), set(), None

        def request(method, path, *, body=None, headers=None):
            nonlocal blob
            if path.startswith("?"):
                self.assertEqual("GET", method)
                query = parse_qs(urlsplit(path).query, keep_blank_values=True)
                self.assertEqual(["container"], query["restype"])
                self.assertEqual(["list"], query["comp"])
                self.assertEqual(["1"], query["maxresults"])
                prefix = query.get("prefix", [None])[0]
                if prefix != BLOB:
                    prefixes.add(prefix)
                    return outside
                calls.add("list")
                xml = (f"<EnumerationResults><Prefix>{BLOB}</Prefix><Blobs><Blob><Name>{listed}</Name>"
                       f"</Blob></Blobs><NextMarker>{marker}</NextMarker></EnumerationResults>")
                return 200, None, None, xml.encode()
            self.assertEqual(BLOB, path)
            calls.add(method)
            if method == "PUT":
                self.assertEqual("*", headers["If-None-Match"])
                self.assertIsNone(blob)
                blob = body
                return 201, None, ETAG, b""
            if method == "GET":
                return 200, None, version, blob if content is None else content
            self.assertEqual("DELETE", method)
            self.assertEqual(ETAG, headers["If-Match"])
            return deletion

        state_probe.probe(SUBSCRIPTION, RUN, request)
        self.assertEqual({"PUT", "GET", "DELETE", "list"}, calls)
        self.assertTrue({None, "", "route66/", f"route66/{SUBSCRIPTION}", "route66-admin/",
                         f"route66-admin/{SUBSCRIPTION}/", "unrelated/"}.issubset(prefixes))

    def test_only_touches_the_unique_synthetic_blob_and_checks_denials(self):
        self.exercise()

    def test_success_or_unrelated_errors_do_not_prove_denial(self):
        for change in (dict(deletion=(202, None, None, b"")), dict(outside=(200, None, None, b"")),
                       dict(outside=(403, "AuthenticationFailed", None, b"")),
                       dict(deletion=(404, "BlobNotFound", None, b""))):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.exercise(**change)

    def test_rejects_wrong_content_wrong_listing_and_pagination(self):
        for change in (dict(content=b"wrong"), dict(version='"probe-2"'),
                       dict(listed=BLOB + ".extra"), dict(marker="more")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.exercise(**change)
