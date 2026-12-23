import base64
import copy
import io
import json
import os
import unittest
import uuid
from contextlib import redirect_stderr, redirect_stdout
from types import SimpleNamespace
from unittest.mock import patch
from urllib.parse import parse_qs

import azure_access as access
from azure_plan import endpoints, resource_ids
from bootstrap_controller import identity_name
from live_identity import AUDIENCES, CANDIDATE, claims, validate_manifest


def identifier(n):
    return str(uuid.UUID(int=n))


def unsigned(**fields):
    encoded = base64.urlsafe_b64encode(json.dumps(fields).encode()).decode().rstrip("=")
    return f"test.{encoded}.invalid"


WORKFLOW = "late4dtrain/route66/.github/workflows/"
IMMUTABLE = "repo:late4dtrain@52351969/route66@889549186:"
MAIN = "refs/heads/main"


class AccessTests(unittest.TestCase):
    def setUp(self):
        self.now = 2_000_000_000
        self.clock = self.enterContext(patch.object(access, "utc", return_value=self.now))
        self.enterContext(patch("live_identity.utc", self.clock))
        subscription = identifier(2)
        self.scope = SimpleNamespace(tenant=identifier(1), subscription=subscription, client=identifier(3),
                                     targets=lambda deployment, release: resource_ids(
                                         subscription, "rg-example", deployment, release))
        self.enterContext(patch.object(access, "Scope", return_value=self.scope))
        self.identities = {role: dict(name=identity_name(subscription, role), client=identifier(n + 10),
                                      principal=identifier(n + 20)) for n, role in enumerate(AUDIENCES)}
        self.deployment = "ci-123-1"
        self.env = dict(GITHUB_REPOSITORY=access.REPOSITORY, GITHUB_REPOSITORY_OWNER_ID="52351969",
                        GITHUB_REPOSITORY_ID="889549186", GITHUB_SHA="a" * 40, GITHUB_RUN_ID="123",
                        GITHUB_RUN_ATTEMPT="1", GITHUB_REF=MAIN, GITHUB_REF_PROTECTED="true",
                        GITHUB_EVENT_NAME="workflow_dispatch", CANDIDATE_SHA="a" * 40,
                        GITHUB_WORKFLOW_SHA="a" * 40, GITHUB_WORKFLOW_REF=WORKFLOW + "integration-tests.yml@" + MAIN,
                        RUNNER_ENVIRONMENT="github-hosted", ORIGINAL_DEPLOYMENT=self.deployment,
                        ROUTE66_AZURE_IDENTITIES=json.dumps(self.identities), AZURE_SQL_SETUP_IPV4="8.8.8.8",
                        AZURE_SQL_TEST_IPV4="9.9.9.9", TERRAFORM_DEADLINE=str(self.now + 1000),
                        ACTIONS_ID_TOKEN_REQUEST_URL="https://example.actions.githubusercontent.com/oidc?api-version=2.0",
                        ACTIONS_ID_TOKEN_REQUEST_TOKEN="test-marker")
        self.enterContext(patch.dict(os.environ, self.env))
        self.record = dict(deployment=self.deployment, candidate=self.env["CANDIDATE_SHA"], release="manual",
                           resources=self.scope.targets(self.deployment, "manual"), expires=self.now + 7200,
                           phase="ready", reuse_after=self.now + 8100,
                           sql_setup_ipv4="8.8.8.8", sql_test_ipv4="9.9.9.9",
                           sql_admin_id=self.identities["sql_setup"]["principal"],
                           sql_admin_login=self.identities["sql_setup"]["name"])
        self.outputs = endpoints(self.record["resources"])
        self.fetch = self.enterContext(patch.object(access, "fetch", return_value=b"8.8.8.8\n"))
        self.capture = self.enterContext(patch.object(access, "capture"))
        self.verify = self.enterContext(patch.object(access, "verify_assignments"))
        self.address = self.enterContext(patch("azure_handoff.test_ipv4", return_value="9.9.9.9"))
        self.encrypt = self.enterContext(patch("azure_handoff.encrypt"))

    def test_prepare_verifies_baseline_before_apply_and_after_cleanup(self):
        access.prepare_settings(self.scope, self.deployment)
        self.assertEqual(self.record["sql_admin_id"], os.environ["AZURE_SQL_ADMIN_ID"])
        self.assertEqual(self.record["sql_admin_login"], os.environ["AZURE_SQL_ADMIN_LOGIN"])
        self.assertEqual(self.record["sql_test_ipv4"], os.environ["AZURE_SQL_TEST_IPV4"])
        self.address.assert_called_once_with()
        self.verify.assert_called_once_with(self.scope, self.identities)
        access.before_apply(self.record)
        self.assertEqual(2, self.verify.call_count)
        self.fetch.reset_mock()
        with patch.dict(os.environ, GITHUB_RUN_ID="456", AZURE_SQL_SETUP_IPV4=""):
            access.verify_clean(self.record)
            access.verify_clean(None)
        self.assertEqual(4, self.verify.call_count)
        self.fetch.assert_not_called()

    def test_baseline_drift_blocks_apply_and_cleanup_confirmation(self):
        self.verify.side_effect = ValueError("Unapproved grant")
        for check in (access.before_apply, access.verify_clean):
            with self.subTest(check=check.__name__), self.assertRaisesRegex(ValueError, "Unapproved grant"):
                check(self.record)

    def test_network_requires_agreement_and_two_distinct_valid_public_sources(self):
        for invalid in ("0.0.0.0", "127.0.0.1", "169.254.169.254", "10.0.0.1", "224.0.0.1",
                        "192.0.2.1", "::1", "8.8.8.8/32", "8.8.8.8\n9.9.9.9", "8.8.8.8 ", ""):
            with self.subTest(value=invalid), self.assertRaises(ValueError):
                access.public_address(invalid)
        for value in ("8.8.8.8", "10.0.0.1"):
            self.address.return_value = value
            with self.assertRaises(ValueError):
                access.prepare_settings(self.scope, self.deployment)
        self.fetch.side_effect = [b"8.8.8.8", b"8.8.4.4", b"8.8.4.4", b"8.8.4.4"]
        with self.assertRaisesRegex(ValueError, "disagree"):
            access.prepare_settings(self.scope, self.deployment)
        with self.assertRaisesRegex(ValueError, "changed"):
            access.before_apply(self.record)
        self.verify.assert_not_called()

    def test_rejects_duplicate_malformed_or_reused_inventory_before_remote_verification(self):
        for role, key, value in (("bus", "principal", self.identities["tables"]["client"]),
                                 ("tables", "client", self.scope.client), ("sql_runtime", "principal", identifier(0)),
                                 ("bus_admin", "name", "another-namespace"), ("sql_setup", "extra", "unapproved"),
                                 ("sql_setup", "principal", identifier(42)), ("bus", "client", None)):
            bad = copy.deepcopy(self.identities)
            bad[role][key] = value
            with self.subTest(role=role, key=key), patch.dict(
                    os.environ, ROUTE66_AZURE_IDENTITIES=json.dumps(bad)), self.assertRaises(ValueError):
                access.before_apply(self.record)
        duplicate = '{"bus":null,' + json.dumps(self.identities)[1:]
        for value in ("null", "{}", duplicate):
            with patch.dict(os.environ, ROUTE66_AZURE_IDENTITIES=value), self.assertRaises(ValueError):
                access.before_apply(self.record)
        self.verify.assert_not_called()

    def test_untrusted_repository_event_runner_and_oidc_url_are_rejected_before_request(self):
        for change in (dict(GITHUB_REPOSITORY="other/route66"), dict(GITHUB_REPOSITORY_OWNER_ID="52351970"),
                       dict(GITHUB_REPOSITORY_ID="889549187"), dict(GITHUB_REF_PROTECTED="false"),
                       dict(GITHUB_EVENT_NAME="pull_request"), dict(GITHUB_EVENT_NAME="pull_request_target"),
                       dict(GITHUB_EVENT_NAME="workflow_run"), dict(GITHUB_EVENT_NAME="push"),
                       dict(GITHUB_EVENT_NAME="schedule"), dict(GITHUB_REF="refs/heads/work"),
                       dict(GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.2.3-"),
                       dict(RUNNER_ENVIRONMENT="self-hosted"), dict(GITHUB_WORKFLOW_SHA="d" * 40),
                       dict(GITHUB_WORKFLOW_REF=WORKFLOW + "other.yml@" + MAIN), dict(CANDIDATE_SHA="e" * 40)):
            with self.subTest(change=change), patch.dict(os.environ, **change), self.assertRaises(ValueError):
                access.assertion()
        for url in ("https://example.org/oidc", "http://example.actions.githubusercontent.com/token",
                    "https://example.actions.githubusercontent.com:444", "https://user@example.actions.githubusercontent.com",
                    "https://example.actions.githubusercontent.com/?%61udience=other"):
            with self.subTest(url=url), patch.dict(os.environ, ACTIONS_ID_TOKEN_REQUEST_URL=url), self.assertRaises(ValueError):
                access.assertion()
        self.fetch.assert_not_called()

    def assertion_claims(self):
        env = os.environ
        ref = env["GITHUB_REF"]
        release = ref.startswith("refs/tags/")
        subject = "environment:azure-release" if release else "ref:" + MAIN
        claim = dict(iss=access.ISSUER, aud=access.EXCHANGE, sub=IMMUTABLE + subject,
                     repository=access.REPOSITORY, repository_id="889549186", repository_owner_id="52351969",
                     ref=ref, ref_type="tag" if release else "branch", sha=env["GITHUB_SHA"],
                     event_name=env["GITHUB_EVENT_NAME"], run_id="123", run_attempt="1",
                     workflow_sha=env["GITHUB_WORKFLOW_SHA"], workflow_ref=env["GITHUB_WORKFLOW_REF"],
                     job_workflow_sha=env["CANDIDATE_SHA"], job_workflow_ref=WORKFLOW + "azure-terraform.yml@" + ref,
                     runner_environment="github-hosted", nbf=self.now - 300, iat=self.now, exp=self.now + 300)
        if release:
            claim["environment"] = "azure-release"
        return claim

    def check_assertion(self, claim):
        token = unsigned(**claim)
        self.fetch.return_value = json.dumps(dict(value=token))
        self.assertEqual(token, access.assertion())

    def test_main_claims_bind_exact_issuer_caller_job_run_and_lifetime(self):
        claim = self.assertion_claims()
        self.check_assertion(claim)
        self.assertIn("api-version=2.0&audience=api%3A%2F%2FAzureADTokenExchange", self.fetch.call_args.args[1])
        self.check_assertion(claim | dict(iat=self.now + 10, nbf=self.now + 10))
        for key in claim:
            with self.subTest(missing=key), self.assertRaises(ValueError):
                self.check_assertion({k: v for k, v in claim.items() if k != key})
        for change in (dict(sub="repo:late4dtrain/route66:ref:" + MAIN), dict(repository_id="13"),
                       dict(environment="azure-release"), dict(run_attempt="2"), dict(ref_type="tag"),
                       dict(job_workflow_ref=WORKFLOW + "other.yml@" + MAIN), dict(job_workflow_sha="f" * 40),
                       dict(runner_environment="self-hosted"), dict(exp=self.now), dict(nbf=self.now + 1),
                       dict(iat=self.now + 301, exp=self.now + 601), dict(exp=self.now + 901), dict(nbf=True)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.check_assertion(claim | change)
        for event in ("workflow_dispatch", "schedule"):
            with patch.dict(os.environ, GITHUB_EVENT_NAME=event,
                            GITHUB_WORKFLOW_REF=WORKFLOW + "terraform-azure-destroy.yml@" + MAIN):
                self.check_assertion(self.assertion_claims())

    def test_release_requires_exact_azure_environment_and_supports_annotated_tags(self):
        for tag in ("v0.0.1-pre.1", "v1.2.3"):
            ref = "refs/tags/" + tag
            with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF=ref,
                            GITHUB_WORKFLOW_REF=WORKFLOW + "release.yml@" + ref, GITHUB_SHA="b" * 40):
                claim = self.assertion_claims()
                self.check_assertion(claim)
                self.check_assertion(claim | dict(sha="a" * 40, job_workflow_ref=WORKFLOW + "azure-terraform.yml@" + "a" * 40))
                for change in (dict(environment="nuget"), dict(sub=IMMUTABLE + "ref:" + ref), dict(sha="d" * 40),
                               dict(ref=MAIN), dict(job_workflow_ref=WORKFLOW + "azure-terraform.yml@" + MAIN)):
                    with self.subTest(change=change), self.assertRaises(ValueError):
                        self.check_assertion(claim | change)
                with self.assertRaises(ValueError):
                    access.before_apply(self.record)
                release = self.record | dict(release=tag, resources=self.scope.targets(self.deployment, tag))
                self.fetch.return_value = b"8.8.8.8"
                access.before_apply(release)

    def grant(self, role, tenant, identity):
        token = unsigned(iss=f"https://sts.windows.net/{tenant}/", tid=tenant, oid=identity["principal"],
                         appid=identity["client"], aud=AUDIENCES[role], nbf=self.now - 10, exp=self.now + 3600)
        return dict(token=token, client=identity["client"], principal=identity["principal"], expires=self.now + 3600)

    def test_exchange_validates_role_identity_and_token_lifetime(self):
        identity = self.identities["bus"]
        fields = claims(self.grant("bus", self.scope.tenant, identity)["token"])
        with patch.object(access, "assertion", return_value="synthetic"):
            self.fetch.return_value = json.dumps(dict(access_token=unsigned(**fields), token_type="Bearer"))
            result = access.exchange("bus", self.scope.tenant, identity)
            self.assertEqual(self.now + 3600, result["expires"])
            host, path, _, body = self.fetch.call_args.args
            self.assertEqual("login.microsoftonline.com", host)
            self.assertEqual(f"/{self.scope.tenant}/oauth2/v2.0/token", path)
            self.assertEqual([AUDIENCES["bus"] + "/.default"], parse_qs(body.decode())["scope"])
            for change in (dict(aud=AUDIENCES["tables"]), dict(oid=identifier(99)), dict(appid=identifier(99)),
                           dict(tid=identifier(99)), dict(iss="other"), dict(scp="read"), dict(idtyp="user"),
                           dict(exp=self.now + 900), dict(nbf=self.now + 10), dict(exp=self.now + 7201), dict(nbf=True)):
                self.fetch.return_value = json.dumps(dict(access_token=unsigned(**(fields | change)), token_type="Bearer"))
                with self.subTest(change=change), self.assertRaises(ValueError):
                    access.exchange("bus", self.scope.tenant, identity)

    def test_probes_are_isolated_and_admin_token_never_reaches_the_candidate_or_logs(self):
        log = io.StringIO()
        with redirect_stdout(log), redirect_stderr(log), patch.object(access, "exchange", side_effect=self.grant):
            access.authorize(self.record, self.outputs)
        self.assertEqual("", log.getvalue())
        self.assertEqual(2, self.verify.call_count)
        probes = self.capture.call_args_list
        self.assertEqual(["setup", "runtime", "schema"], [p.args[-1] for p in probes])
        for probe in probes:
            env = probe.kwargs["env"]
            self.assertEqual(("dotnet", str(access.SQL_PROBE)), probe.args[:-1])
            self.assertEqual(["ROUTE66_LIVE_SQL_TOKEN"], [k for k in env if k.endswith("_TOKEN")])
            self.assertNotIn("ROUTE66_AZURE_IDENTITIES", env)
            self.assertEqual("8.8.8.8", env["ROUTE66_LIVE_SQL_EXPECTED_IPV4"])
            self.assertEqual(self.identities["sql_" + probe.args[-1]]["client"], env["ROUTE66_LIVE_SQL_CLIENT_ID"])
        record, manifest = self.encrypt.call_args.args
        self.assertEqual(self.record, record)
        validate_manifest(manifest, self.deployment)
        self.assertEqual(CANDIDATE, set(manifest["grants"]))
        self.assertNotIn(probes[0].kwargs["env"]["ROUTE66_LIVE_SQL_TOKEN"], json.dumps(manifest))

    def test_replaced_target_or_changed_role_baseline_stops_handoff(self):
        with patch.object(access, "exchange", side_effect=self.grant) as exchange:
            for change in (dict(sql_server="invalid"), dict(storage_account_id="invalid"), dict(extra="value")):
                with self.assertRaises(ValueError):
                    access.authorize(self.record, self.outputs | change)
            for change in (dict(candidate="c" * 40), dict(deployment="ci-234-1"), dict(sql_setup_ipv4="9.9.9.9"),
                           dict(sql_test_ipv4="1.1.1.1"), dict(resources={}), dict(sql_admin_id=identifier(42))):
                with self.assertRaises(ValueError):
                    access.authorize(self.record | change, self.outputs)
            exchange.assert_not_called()
            self.verify.side_effect = [None, ValueError("Unapproved grant")]
            with self.assertRaisesRegex(ValueError, "Unapproved grant"):
                access.authorize(self.record, self.outputs)
        self.assertEqual(3, self.capture.call_count)
        self.encrypt.assert_not_called()

    def test_reservation_and_job_deadline_are_checked_before_any_issuance(self):
        with patch.object(access, "exchange") as exchange:
            for change in (dict(phase="applying"), dict(reuse_after=0), dict(reuse_after=self.now + 7530),
                           dict(reuse_after=True), dict(expires=self.now + 1830)):
                with self.subTest(change=change), self.assertRaises(ValueError):
                    access.authorize(self.record | change, self.outputs)
            with patch.dict(os.environ, TERRAFORM_DEADLINE=str(self.now + 30)), self.assertRaises(ValueError):
                access.authorize(self.record, self.outputs)
            exchange.assert_not_called()
        self.encrypt.assert_not_called()

    def test_expiring_budget_blocks_each_new_exchange_and_probe(self):
        for stop_after in range(1, 8):
            calls = []

            def slow_exchange(*args):
                calls.append(args[0])
                if len(calls) == stop_after:
                    self.clock.return_value = self.now + 580
                return self.grant(*args)

            self.capture.reset_mock()
            self.clock.return_value = self.now
            with self.subTest(stop_after=stop_after), patch.object(access, "exchange", side_effect=slow_exchange):
                with self.assertRaisesRegex(ValueError, "issuance window"):
                    access.authorize(self.record, self.outputs)
                self.assertEqual(stop_after, len(calls))
                self.assertEqual(min(stop_after - 1, 3), self.capture.call_count)
        self.encrypt.assert_not_called()

    def test_grant_beyond_reservation_or_stale_before_encryption_is_never_forwarded(self):
        def invalid(*args):
            return self.grant(*args) | dict(expires=self.record["reuse_after"] - 299)

        with patch.object(access, "exchange", side_effect=invalid), self.assertRaisesRegex(ValueError, "reservation"):
            access.authorize(self.record, self.outputs)
        self.capture.assert_not_called()

        def short(*args):
            grant = self.grant(*args)
            if args[0] == "tables":
                lifetime = self.now + 901
                token = unsigned(**(claims(grant["token"]) | dict(exp=lifetime)))
                self.clock.return_value = self.now + 2
                return grant | dict(token=token, expires=lifetime)
            return grant

        with patch.object(access, "exchange", side_effect=short), self.assertRaisesRegex(ValueError, "grant"):
            access.authorize(self.record, self.outputs)
        self.encrypt.assert_not_called()
