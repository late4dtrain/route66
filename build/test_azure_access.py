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
from live_identity import AUDIENCES, CANDIDATE, token_response, validate_manifest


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
                        ROUTE66_AZURE_IDENTITIES=json.dumps(self.identities),
                        TERRAFORM_DEADLINE=str(self.now + 1000),
                        ACTIONS_ID_TOKEN_REQUEST_URL="https://example.actions.githubusercontent.com/oidc?api-version=2.0",
                        ACTIONS_ID_TOKEN_REQUEST_TOKEN="test-marker")
        self.enterContext(patch.dict(os.environ, self.env))
        self.record = dict(deployment=self.deployment, candidate=self.env["CANDIDATE_SHA"], release="manual",
                           resources=self.scope.targets(self.deployment, "manual"), expires=self.now + 7200,
                           phase="ready", reuse_after=self.now + 87300)
        self.outputs = endpoints(self.record["resources"])
        self.fetch = self.enterContext(patch.object(access, "fetch", return_value=b"8.8.8.8\n"))
        self.verify = self.enterContext(patch.object(access, "verify_assignments"))
        self.encrypt = self.enterContext(patch("azure_handoff.encrypt"))

    def test_prepare_verifies_baseline_before_apply_and_after_cleanup(self):
        access.prepare_settings(self.scope, self.deployment)
        self.verify.assert_called_once_with(self.scope, self.identities)
        access.before_apply(self.record)
        self.assertEqual(2, self.verify.call_count)
        self.fetch.reset_mock()
        with patch.dict(os.environ, GITHUB_RUN_ID="456"):
            access.verify_clean(self.record)
            access.verify_clean(None)
        self.assertEqual(4, self.verify.call_count)
        self.fetch.assert_not_called()

    def test_baseline_drift_blocks_apply_and_cleanup_confirmation(self):
        self.verify.side_effect = ValueError("Unapproved grant")
        for check in (access.before_apply, access.verify_clean):
            with self.subTest(check=check.__name__), self.assertRaisesRegex(ValueError, "Unapproved grant"):
                check(self.record)

    def test_rejects_duplicate_malformed_or_reused_inventory_before_remote_verification(self):
        for role, key, value in (("bus", "principal", self.identities["tables"]["client"]),
                                 ("tables", "client", self.scope.client), ("bus", "principal", identifier(0)),
                                 ("bus_admin", "name", "another-namespace"), ("tables", "extra", "unapproved"),
                                 ("tables", "principal", self.scope.tenant), ("bus", "client", None)):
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
        return token_response(role, tenant, identity, dict(token_type="Bearer", expires_in=3600,
                              access_token="opaque-" + role), self.now)

    def test_exchange_uses_requested_identity_and_documented_lifetime_without_decoding_access_tokens(self):
        response = dict(access_token="opaque+access/token==", token_type="Bearer", expires_in=3600)
        with patch.object(access, "assertion", return_value="synthetic"):
            for role, identity in self.identities.items():
                self.fetch.return_value = json.dumps(response)
                grant = access.exchange(role, self.scope.tenant, identity)
                self.assertEqual(self.now + 3600, grant["expires"])
                self.assertEqual(identity["principal"], grant["principal"])
                host, path, _, body = self.fetch.call_args.args
                self.assertEqual("login.microsoftonline.com", host)
                self.assertEqual(f"/{self.scope.tenant}/oauth2/v2.0/token", path)
                params = parse_qs(body.decode())
                self.assertEqual([AUDIENCES[role] + "/.default"], params["scope"])
                self.assertEqual([identity["client"]], params["client_id"])
                self.assertEqual(["client_credentials"], params["grant_type"])

    def test_full_day_tokens_survive_issuance_and_handoff_without_extending_deployment(self):
        def exchange(role, tenant, identity):
            return token_response(role, tenant, identity, dict(token_type="Bearer", expires_in=86400,
                                                               access_token="synthetic-" + role), self.now)

        with patch.object(access, "exchange", side_effect=exchange):
            access.authorize(self.record, self.outputs)
        record, manifest = self.encrypt.call_args.args
        validate_manifest(manifest, self.deployment)
        self.assertEqual(self.now + 7200, record["expires"])
        for grant in manifest["grants"].values():
            self.assertEqual(self.now + 86400, grant["expires"])
            self.assertLess(grant["expires"] + access.CLOCK_MARGIN, record["reuse_after"])

    def test_rejects_invalid_exchange_without_logging_the_response(self):
        response = dict(access_token="private-marker", token_type="Bearer", expires_in=3600)
        log = io.StringIO()
        with patch.object(access, "assertion", return_value="synthetic"), redirect_stdout(log):
            for change in (dict(token_type="other"), dict(expires_in=900), dict(expires_in=True),
                           dict(expires_in=86401), dict(expires_in="3600"), dict(access_token=""),
                           dict(access_token="bad\nvalue"), dict(access_token="x" * 8193)):
                self.fetch.return_value = json.dumps(response | change)
                with self.assertRaises(ValueError):
                    access.exchange("bus", self.scope.tenant, self.identities["bus"])
        self.assertNotIn("private-marker", log.getvalue())
        self.assertIn("Rejected bus response", log.getvalue())
        for category in ("bearer type", "non-integer", "one-day reservation", "usable lifetime", "bearer value"):
            self.assertIn(category, log.getvalue())

    def test_diagnostic_checks_each_role_without_exporting_credentials(self):
        log = io.StringIO()
        with patch.object(access, "verified_identities", return_value=self.identities), \
                patch.object(access, "exchange", return_value="private-marker") as issue, redirect_stdout(log):
            self.assertIsNone(access.check_exchanges(self.scope))
            self.assertEqual(sorted(CANDIDATE), [c.args[0] for c in issue.call_args_list])
            issue.side_effect = ValueError("private-marker")
            with self.assertRaises(ValueError):
                access.check_exchanges(self.scope)
            self.assertEqual(2 * len(CANDIDATE), issue.call_count)
        self.assertNotIn("private-marker", log.getvalue())

    def test_rejects_swapped_service_bus_roles_and_relabelled_identity(self):
        with patch.object(access, "exchange", side_effect=self.grant):
            access.authorize(self.record, self.outputs)
        _, manifest = self.encrypt.call_args.args
        grants = manifest["grants"]
        grants["bus"], grants["bus_admin"] = grants["bus_admin"], grants["bus"]
        with self.assertRaises(ValueError):
            validate_manifest(manifest, self.deployment)
        grants["bus"], grants["bus_admin"] = grants["bus_admin"], grants["bus"]
        grants["bus"]["principal"] = identifier(999)
        with self.assertRaises(ValueError):
            validate_manifest(manifest, self.deployment)

    def test_only_native_grants_reach_the_candidate_and_never_the_log(self):
        log = io.StringIO()
        with redirect_stdout(log), redirect_stderr(log), patch.object(access, "exchange", side_effect=self.grant):
            access.authorize(self.record, self.outputs)
        self.assertEqual("", log.getvalue())
        self.assertEqual(2, self.verify.call_count)
        record, manifest = self.encrypt.call_args.args
        self.assertEqual(self.record, record)
        validate_manifest(manifest, self.deployment)
        self.assertEqual(CANDIDATE, set(manifest["grants"]))
        self.assertEqual(set(manifest["grants"]), {"bus_admin", "bus", "tables"})

    def test_replaced_target_or_changed_role_baseline_stops_handoff(self):
        with patch.object(access, "exchange", side_effect=self.grant) as exchange:
            for change in (dict(servicebus_namespace="invalid"), dict(storage_account_id="invalid"), dict(extra="value")):
                with self.assertRaises(ValueError):
                    access.authorize(self.record, self.outputs | change)
            for change in (dict(candidate="c" * 40), dict(deployment="ci-234-1"), dict(resources={})):
                with self.assertRaises(ValueError):
                    access.authorize(self.record | change, self.outputs)
            exchange.assert_not_called()
            self.verify.side_effect = [None, ValueError("Unapproved grant")]
            with self.assertRaisesRegex(ValueError, "Unapproved grant"):
                access.authorize(self.record, self.outputs)
        self.encrypt.assert_not_called()

    def test_reservation_and_job_deadline_are_checked_before_any_issuance(self):
        with patch.object(access, "exchange") as exchange:
            for change in (dict(phase="applying"), dict(reuse_after=0), dict(reuse_after=self.now + 86730),
                           dict(reuse_after=True), dict(expires=self.now + 1830)):
                with self.subTest(change=change), self.assertRaises(ValueError):
                    access.authorize(self.record | change, self.outputs)
            with patch.dict(os.environ, TERRAFORM_DEADLINE=str(self.now + 30)), self.assertRaises(ValueError):
                access.authorize(self.record, self.outputs)
            exchange.assert_not_called()
        self.encrypt.assert_not_called()

    def test_expiring_budget_blocks_each_new_exchange(self):
        for stop_after in range(1, 4):
            calls = []

            def slow_exchange(*args):
                calls.append(args[0])
                if len(calls) == stop_after:
                    self.clock.return_value = self.now + 580
                return self.grant(*args)

            self.clock.return_value = self.now
            with self.subTest(stop_after=stop_after), patch.object(access, "exchange", side_effect=slow_exchange):
                with self.assertRaisesRegex(ValueError, "issuance window"):
                    access.authorize(self.record, self.outputs)
                self.assertEqual(stop_after, len(calls))
        self.encrypt.assert_not_called()

    def test_grant_beyond_reservation_or_stale_before_encryption_is_never_forwarded(self):
        def invalid(*args):
            return self.grant(*args) | dict(expires=self.record["reuse_after"] - 299)

        with patch.object(access, "exchange", side_effect=invalid), self.assertRaisesRegex(ValueError, "reservation"):
            access.authorize(self.record, self.outputs)

        def short(*args):
            grant = self.grant(*args)
            if args[0] == "tables":
                grant = token_response("tables", args[1], args[2], dict(token_type="Bearer",
                                       expires_in=901, access_token="short"), self.now)
                self.clock.return_value = self.now + 2
                return grant
            return grant

        with patch.object(access, "exchange", side_effect=short), self.assertRaisesRegex(ValueError, "grant"):
            access.authorize(self.record, self.outputs)
        self.encrypt.assert_not_called()
