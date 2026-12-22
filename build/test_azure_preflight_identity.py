import base64
import io
import json
import os
import re
import textwrap
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit


WORKFLOW = Path(__file__).resolve().parents[1] / ".github/workflows/azure-preflight.yml"
AUDIENCE = "api://AzureADTokenExchange"
CLASSIC = "repo:late4dtrain/route66:ref:refs/heads/main"
IMMUTABLE = "repo:late4dtrain@101/route66@202:ref:refs/heads/main"
ENVIRONMENT = {
    "GITHUB_REPOSITORY": "late4dtrain/route66", "GITHUB_REPOSITORY_OWNER_ID": "101",
    "GITHUB_REPOSITORY_ID": "202", "GITHUB_REF": "refs/heads/main",
    "GITHUB_SHA": "a" * 40, "GITHUB_EVENT_NAME": "workflow_dispatch",
    "ACTIONS_ID_TOKEN_REQUEST_URL": "https://example.actions.githubusercontent.com/oidc?api-version=2.0",
    "ACTIONS_ID_TOKEN_REQUEST_TOKEN": "request-marker",
}
CLAIMS = {
    "iss": "https://token.actions.githubusercontent.com", "aud": AUDIENCE,
    "repository": "late4dtrain/route66", "repository_id": "202", "repository_owner_id": "101",
    "ref": "refs/heads/main", "sha": "a" * 40, "event_name": "workflow_dispatch", "sub": CLASSIC,
}


def response_body(claims):
    payload = base64.urlsafe_b64encode(json.dumps(claims).encode()).decode().rstrip("=")
    return json.dumps({"value": f"header.{payload}.signature-marker"}).encode()


class AzurePreflightIdentityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # Exercise the actual inline step without checking out code in the identity job.
        workflow = WORKFLOW.read_text(encoding="utf-8")
        job = workflow.partition("\n  identity:\n")[2]
        job = re.split(r"\n  \S", job, maxsplit=1)[0]
        step = re.search(r"^        shell: python\n        run: \|\n((?:          .*\n|\n)+)", job + "\n", re.M)
        if not step:
            raise AssertionError("Missing preflight identity Python step")
        cls.script = compile(textwrap.dedent(step[1]), "<preflight identity>", "exec")

    def setUp(self):
        self.enterContext(patch.dict(os.environ, ENVIRONMENT, clear=True))
        self.stdout = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.stderr = self.enterContext(patch("sys.stderr", new_callable=io.StringIO))
        self.https = self.enterContext(patch("http.client.HTTPSConnection", autospec=True))
        self.connection = self.https.return_value
        self.response = self.connection.getresponse.return_value
        self.response.status = 200
        self.response.read.return_value = response_body(CLAIMS)

    def assert_rejected(self):
        with self.assertRaises(SystemExit) as failure:
            exec(self.script, {"__name__": "__main__"})
        self.assertEqual("Unable to verify the expected GitHub main subject.", failure.exception.code)
        self.assertEqual("", self.stdout.getvalue())
        self.assertEqual("", self.stderr.getvalue())

    def test_accepts_exact_main_subjects_and_requests_only_the_azure_audience(self):
        for kind, subject in (("classic", CLASSIC), ("immutable", IMMUTABLE)):
            with self.subTest(kind=kind):
                self.https.reset_mock()
                self.response.read.return_value = response_body(CLAIMS | {"sub": subject})
                exec(self.script, {"__name__": "__main__"})
                self.assertEqual(f"Verified {kind} main subject.\n", self.stdout.getvalue())
                self.assertEqual("", self.stderr.getvalue())
                self.stdout.seek(0)
                self.stdout.truncate()
                self.https.assert_called_once()
                self.assertEqual("example.actions.githubusercontent.com", self.https.call_args.args[0])
                self.connection.request.assert_called_once()
                request = self.connection.request.call_args
                self.assertEqual("GET", request.args[0])
                target = urlsplit(request.args[1])
                self.assertEqual("/oidc", target.path)
                self.assertEqual({"api-version": ["2.0"], "audience": [AUDIENCE]}, parse_qs(target.query))
                self.assertEqual("Bearer request-marker", request.kwargs["headers"]["Authorization"])
                self.response.read.assert_called_once_with(16385)

    def test_rejects_missing_or_mismatched_claims(self):
        mismatches = {
            "iss": "https://other.example", "aud": "api://other", "repository": "other/route66",
            "repository_id": "303", "repository_owner_id": "404", "ref": "refs/heads/other",
            "sha": "b" * 40, "event_name": "pull_request", "sub": "repo:late4dtrain/route66:pull_request",
        }
        for key, value in mismatches.items():
            for missing in (True, False):
                with self.subTest(key=key, missing=missing):
                    claims = CLAIMS | {key: value}
                    if missing:
                        del claims[key]
                    self.response.read.return_value = response_body(claims)
                    self.assert_rejected()

    def test_rejects_wrong_subject_identity_or_context_even_with_matching_claims(self):
        for subject in (IMMUTABLE.replace("@101", "@404"), IMMUTABLE.replace("@202", "@303"),
                        CLASSIC.replace("late4dtrain", "other"), CLASSIC.replace("main", "other")):
            with self.subTest(subject=subject):
                self.response.read.return_value = response_body(CLAIMS | {"sub": subject})
                self.assert_rejected()

    def test_rejects_untrusted_endpoints_without_sending_credentials(self):
        for url in ("http://example.actions.githubusercontent.com/oidc", "https://other.example/oidc",
                    "https://example.actions.githubusercontent.com.other.example/oidc",
                    "https://example.actions.githubusercontent.com@other.example/oidc"):
            with self.subTest(url=url), patch.dict(os.environ, {"ACTIONS_ID_TOKEN_REQUEST_URL": url}):
                self.assert_rejected()
                self.https.assert_not_called()

    def test_rejects_http_errors_malformed_and_oversized_responses_without_leaking_details(self):
        for status, body in ((302, response_body(CLAIMS)), (403, b"error-marker"), (200, b"error-marker"),
                             (200, b"{}"), (200, b'{"value":"malformed-marker"}'),
                             (200, response_body(CLAIMS).ljust(16385))):
            with self.subTest(status=status, length=len(body)):
                self.response.status = status
                self.response.read.return_value = body
                self.assert_rejected()
        self.connection.request.side_effect = OSError("connection-marker")
        self.assert_rejected()
