"""Exercise the inline sign-in job with fake endpoints and synthetic credentials."""

import base64
import io
import json
import os
import re
import textwrap
import unittest
from pathlib import Path
from unittest.mock import Mock, call, patch
from urllib.parse import parse_qs, urlsplit


WORKFLOW = Path(__file__).resolve().parents[3] / ".github/workflows/entra-ci-signin.yml"
WORKFLOW_REF = "late4dtrain/route66/.github/workflows/entra-ci-signin.yml@refs/heads/main"
SHA = "a" * 40
AUDIENCE = "api://AzureADTokenExchange"
TENANT = "aaaaaaaa-1111-2222-3333-444444444444"
CLIENT = "bbbbbbbb-1111-2222-3333-444444444444"
ENV = {
    "GITHUB_EVENT_NAME": "workflow_dispatch", "GITHUB_REF": "refs/heads/main", "GITHUB_SHA": SHA,
    "GITHUB_REPOSITORY": "late4dtrain/route66", "GITHUB_REPOSITORY_OWNER_ID": "52351969",
    "GITHUB_REPOSITORY_ID": "889549186", "GITHUB_RUN_ID": "1234", "GITHUB_RUN_ATTEMPT": "1",
    "GITHUB_WORKFLOW_REF": WORKFLOW_REF, "GITHUB_WORKFLOW_SHA": SHA,
    "REPOSITORY_VISIBILITY": "public", "REPOSITORY_FORK": "false",
    "ROUTE66_SIGNIN_TENANT_ID": TENANT, "ROUTE66_SIGNIN_CLIENT_ID": CLIENT,
    "ACTIONS_ID_TOKEN_REQUEST_URL": "https://example.actions.githubusercontent.com/oidc?api-version=2.0",
    "ACTIONS_ID_TOKEN_REQUEST_TOKEN": "fake-request-token",
}
CLAIMS = {
    "iss": "https://token.actions.githubusercontent.com", "aud": AUDIENCE, "event_name": "workflow_dispatch",
    "repository": "late4dtrain/route66", "repository_owner_id": "52351969", "repository_id": "889549186",
    "repository_visibility": "public", "sha": SHA, "ref": "refs/heads/main",
    "workflow_sha": SHA, "workflow_ref": WORKFLOW_REF, "run_id": "1234", "run_attempt": "1",
    "sub": "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main",
}
TOKEN = dict(token_type="Bearer", access_token="fake-response-token", expires_in=3600)


def assertion(claims):
    payload = base64.urlsafe_b64encode(json.dumps(claims).encode()).decode().rstrip("=")
    return f"header.{payload}.fake-signature"


class EntraSignInTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        workflow = WORKFLOW.read_text(encoding="utf-8")
        cls.header, separator, script = workflow.partition("        shell: python\n        run: |\n")
        if not separator or any(line and not line.startswith("          ") for line in script.splitlines()):
            raise AssertionError("Expected one final inline Python step")
        cls.script = compile(textwrap.dedent(script), "<entra-ci-signin>", "exec")

    def setUp(self):
        self.enterContext(patch.dict(os.environ, ENV, clear=True))
        self.out = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.err = self.enterContext(patch("sys.stderr", new_callable=io.StringIO))
        self.https = self.enterContext(patch("http.client.HTTPSConnection", autospec=True))
        self.github, self.entra = Mock(), Mock()
        self.responses = [connection.getresponse.return_value for connection in (self.github, self.entra)]
        for response, data in zip(self.responses, ({"value": assertion(CLAIMS)}, TOKEN)):
            response.status = 200
            response.read.return_value = json.dumps(data).encode()

    def execute(self):
        self.https.reset_mock()
        self.https.side_effect = [self.github, self.entra]
        exec(self.script, {"__name__": "__main__"})

    def rejected(self, requests):
        with self.assertRaises(SystemExit) as failure:
            self.execute()
        self.assertEqual("Entra sign-in proof failed.", failure.exception.code)
        self.assertEqual("", self.out.getvalue() + self.err.getvalue())
        self.assertEqual(requests, self.https.call_count)

    def test_single_manual_job_has_no_checkout_or_other_permissions(self):
        self.assertIn("\non:\n  workflow_dispatch:\n\npermissions: {}\n\njobs:\n  signin:\n", self.header)
        self.assertIn("    permissions:\n      id-token: write\n    steps:", self.header)
        self.assertEqual(2, self.header.count("permissions:"))
        self.assertEqual(1, self.header.count("      - "))
        self.assertNotIn("uses:", self.header)
        self.assertIn("    runs-on: ubuntu-24.04\n    timeout-minutes: 2", self.header)
        self.assertEqual(["ROUTE66_SIGNIN_TENANT_ID", "ROUTE66_SIGNIN_CLIENT_ID"],
                         re.findall(r"secrets\.([A-Z0-9_]+)", self.header))

    def test_only_github_and_entra_are_called_and_no_credentials_are_logged(self):
        self.execute()
        self.assertEqual([call("example.actions.githubusercontent.com", timeout=15),
                          call("login.microsoftonline.com", timeout=15)], self.https.call_args_list)
        self.github.request.assert_called_once()
        method, target = self.github.request.call_args.args
        self.assertEqual(("GET", "/oidc"), (method, urlsplit(target).path))
        self.assertEqual({"api-version": ["2.0"], "audience": [AUDIENCE]}, parse_qs(urlsplit(target).query))
        self.assertEqual(dict(body=None, headers={"Authorization": "Bearer fake-request-token"}),
                         self.github.request.call_args.kwargs)
        self.entra.request.assert_called_once()
        post = self.entra.request.call_args
        self.assertEqual(("POST", f"/{TENANT}/oauth2/v2.0/token"), post.args)
        self.assertEqual({"Content-Type": "application/x-www-form-urlencoded"}, post.kwargs["headers"])
        self.assertEqual({
            "grant_type": ["client_credentials"], "scope": ["https://management.azure.com/.default"],
            "client_id": [CLIENT], "client_assertion": [assertion(CLAIMS)],
            "client_assertion_type": ["urn:ietf:params:oauth:client-assertion-type:jwt-bearer"],
        }, parse_qs(post.kwargs["body"], keep_blank_values=True))
        for response in self.responses:
            response.read.assert_called_once_with(16385)
        self.assertEqual("Verified immutable main sign-in. No Azure resource API calls were made.\n",
                         self.out.getvalue())
        self.assertEqual("", self.err.getvalue())

    def test_wrong_context_or_invalid_identifiers_stop_before_github(self):
        changes = {
            "GITHUB_REPOSITORY": "late4dtrain/Route66", "GITHUB_REPOSITORY_ID": "1",
            "GITHUB_REPOSITORY_OWNER_ID": "2", "GITHUB_REF": "refs/heads/Main",
            "GITHUB_EVENT_NAME": "pull_request", "GITHUB_RUN_ATTEMPT": "2",
            "GITHUB_WORKFLOW_REF": WORKFLOW_REF.upper(), "GITHUB_WORKFLOW_SHA": "b" * 40,
            "REPOSITORY_VISIBILITY": "private", "REPOSITORY_FORK": "true",
        }
        for key, value in changes.items():
            with self.subTest(key=key), patch.dict(os.environ, {key: value}):
                self.rejected(0)
        for key in ("ROUTE66_SIGNIN_TENANT_ID", "ROUTE66_SIGNIN_CLIENT_ID"):
            for value in ("", "common", TENANT.upper(), CLIENT.replace("-", ""), "00000000-0000-0000-0000-000000000000"):
                with self.subTest(key=key, value=value), patch.dict(os.environ, {key: value}):
                    self.rejected(0)

    def test_untrusted_endpoints_never_receive_the_request_token(self):
        url = ENV["ACTIONS_ID_TOKEN_REQUEST_URL"]
        for value in (url.replace("https", "http"), url.replace(".com", ".com.invalid"),
                      url.replace("example", "user@example"), url.replace(".com", ".com:8080"),
                      url + "&audience=other", url + "#unexpected"):
            with self.subTest(value=value), patch.dict(os.environ, ACTIONS_ID_TOKEN_REQUEST_URL=value):
                self.rejected(0)

    def test_missing_claims_classic_subject_different_run_or_reusable_workflow_stop_before_entra(self):
        invalid = [dict(CLAIMS, sub="repo:late4dtrain/route66:ref:refs/heads/main"),
                   dict(CLAIMS, job_workflow_ref=WORKFLOW_REF.upper()), dict(CLAIMS, job_workflow_sha="b" * 40)]
        for key, value in CLAIMS.items():
            invalid.append({k: v for k, v in CLAIMS.items() if k != key})
            invalid.append(CLAIMS | {key: value + "x"})
        for index, claims in enumerate(invalid):
            with self.subTest(index=index):
                self.responses[0].read.return_value = json.dumps({"value": assertion(claims)}).encode()
                self.rejected(1)

    def test_redirects_errors_and_bad_bodies_fail_closed_on_both_endpoints(self):
        for index, response in enumerate(self.responses):
            for status, body in ((302, b"redirect"), (400, b"private-error"), (200, b"invalid"),
                                 (200, b"{}"), (200, response.read.return_value.ljust(16385))):
                with (self.subTest(index=index, status=status, length=len(body)),
                      patch.object(response, "status", status), patch.object(response, "read", return_value=body)):
                    self.rejected(index + 1)
            with patch.object(response, "read", side_effect=TimeoutError("private-error")):
                self.rejected(index + 1)

    def test_successful_http_status_alone_is_insufficient(self):
        for change in (dict(access_token=" "), dict(token_type="Other"), dict(expires_in=0), dict(expires_in=True)):
            with self.subTest(change=change):
                self.responses[1].read.return_value = json.dumps(TOKEN | change).encode()
                self.rejected(2)
