import base64
import copy
import json
import os
import unittest
import uuid
from types import SimpleNamespace
from unittest.mock import Mock, patch

import azure_access as access
from azure_plan import resource_ids
from live_identity import AUDIENCES, CANDIDATE, targets


def identifier(n):
    return str(uuid.UUID(int=n))


def unsigned(**fields):
    encoded = base64.urlsafe_b64encode(json.dumps(fields).encode()).decode().rstrip("=")
    return f"test.{encoded}.invalid"


class AccessTests(unittest.TestCase):
    def setUp(self):
        self.env = dict(GITHUB_REPOSITORY=access.REPOSITORY, GITHUB_REPOSITORY_OWNER_ID="52351969",
                        GITHUB_REPOSITORY_ID="889549186", GITHUB_SHA="a" * 40, GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1",
                        GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch", CANDIDATE_SHA="b" * 40,
                        AZURE_BOOTSTRAP_ACCOUNT="examplecontrol", AZURE_BOOTSTRAP_CONTAINER="proof",
                        AZURE_SQL_SETUP_IPV4="8.8.8.8",
                        ACTIONS_ID_TOKEN_REQUEST_URL="https://example.actions.githubusercontent.com/oidc?api-version=2.0",
                        ACTIONS_ID_TOKEN_REQUEST_TOKEN="test-marker")
        self.enterContext(patch.dict(os.environ, self.env))
        self.scope = SimpleNamespace(tenant=identifier(1), subscription=identifier(2), client=identifier(3),
                                     account="examplestate", request=Mock())
        self.enterContext(patch.object(access, "Scope", return_value=self.scope))
        self.deployment = "ci-123-1"
        self.targets = targets(self.scope.subscription, self.deployment)
        self.resources = resource_ids(self.scope.subscription, "rg-example", self.deployment)
        suffix = self.targets["servicebus_namespace"].split(".")[0][-20:]
        self.identities = {role: dict(name=f"r66-{suffix}-{role.replace('_', '-')}",
                                      client=identifier(n + 10), principal=identifier(n + 20))
                           for n, role in enumerate(AUDIENCES)}
        self.record = dict(deployment=self.deployment, candidate=self.env["CANDIDATE_SHA"],
                           operation="provision", resources=self.resources, expires=access.utc() + 7200,
                           sql_admin_id=self.identities["sql_setup"]["principal"],
                           sql_admin_login=self.identities["sql_setup"]["name"])
        self.clean = dict(deployment=self.deployment, candidate=self.record["candidate"], phase="clean",
                          identities={}, grants={}, verified_absent=True)
        self.prepared = dict(deployment=self.deployment, candidate=self.record["candidate"],
                             subject="repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main", phase="prepared",
                             tenant=self.scope.tenant, subscription=self.scope.subscription,
                             identities=self.identities, grants={})
        grants = {role: self.resources[target] + "/providers/Microsoft.Authorization/roleAssignments/"
                  + str(uuid.uuid5(uuid.NAMESPACE_URL, f"route66/{suffix}/{role}"))
                  for role, target in (("sender", "namespace"), ("receiver", "namespace"),
                                       ("setup", "namespace"), ("tables", "storage"))}
        self.active = dict(self.prepared, phase="active", grants=grants)
        self.outputs = self.targets | {name + "_id": self.resources[role] for name, role in
                                       (("servicebus_namespace", "namespace"), ("storage_account", "storage"),
                                        ("sql_database", "sql_database"), ("sql_server", "sql_server"))}
        self.fetch = self.enterContext(patch.object(access, "fetch"))
        self.capture = self.enterContext(patch.object(access, "capture"))
        self.enterContext(patch.object(access.time, "sleep"))

    def test_first_use_waits_for_operator_then_rechecks_the_admin(self):
        self.fetch.return_value = b"8.8.8.8\n"
        blob = json.dumps(self.prepared).encode()
        self.scope.request.side_effect = [(None, None), (blob, "1"), (blob, "1")]
        access.prepare_settings(self.scope, self.deployment)
        self.assertEqual(self.record["sql_admin_id"], os.environ["AZURE_SQL_ADMIN_ID"])
        access.before_apply(self.record)
        self.assertEqual([True, True, False], [call.kwargs["missing"] for call in self.scope.request.call_args_list])

    def test_bootstrap_must_be_independent_and_cannot_overlap_other_work(self):
        with patch.dict(os.environ, AZURE_BOOTSTRAP_ACCOUNT=self.scope.account):
            with self.assertRaises(ValueError):
                access.control(self.scope)
        self.scope.request.assert_not_called()
        other = dict(self.prepared, deployment="ci-999-1")
        self.scope.request.return_value = json.dumps(other).encode(), "1"
        with self.assertRaises(ValueError):
            access.await_phase(self.scope, self.deployment, "prepared")
        with patch.object(access.time, "monotonic", side_effect=[0, 301]), self.assertRaises(TimeoutError):
            access.await_phase(self.scope, self.deployment, "active")

    def test_network_pins_both_responses_and_rejects_private_routes(self):
        self.fetch.side_effect = [b"8.8.8.8", b"8.8.4.4"]
        with self.assertRaises(ValueError):
            access.check_egress("AZURE_SQL_SETUP_IPV4")
        with patch.dict(os.environ, AZURE_SQL_SETUP_IPV4="169.254.169.254"), self.assertRaises(ValueError):
            access.check_egress("AZURE_SQL_SETUP_IPV4")
        self.assertEqual(2, self.fetch.call_count)

    def test_rejects_identity_reuse_cross_run_or_wider_grants(self):
        for change in (dict(tenant=identifier(9)), dict(candidate="d" * 40), dict(deployment="ci-777-1"),
                       dict(subject="repo:late4dtrain/route66:ref:refs/heads/main"), dict(phase="prepared"),
                       dict(grants={}), dict(grants=self.active["grants"] | {"tables": "/subscriptions/example"}),
                       dict(unexpected=True)):
            with self.subTest(change=list(change)), self.assertRaises(ValueError):
                access.validate(self.scope, self.record, self.active | change, "active")
        for role, key, value in (("bus", "principal", self.identities["tables"]["principal"]),
                                 ("sql_setup", "principal", identifier(45)), ("tables", "client", self.scope.client),
                                 ("bus_admin", "name", "another-namespace")):
            item = copy.deepcopy(self.active)
            item["identities"][role][key] = value
            with self.subTest(role=role), self.assertRaises(ValueError):
                access.validate(self.scope, self.record, item, "active")

    def test_replaced_repository_is_rejected_before_token_request(self):
        for change in (dict(GITHUB_REPOSITORY="other/route66"), dict(GITHUB_REPOSITORY_OWNER_ID="52351970"),
                       dict(GITHUB_REPOSITORY_ID="889549187")):
            with self.subTest(change=change), patch.dict(os.environ, **change), self.assertRaises(ValueError):
                access.assertion()
        self.fetch.assert_not_called()

    def test_issuer_is_bound_to_this_immutable_workflow_attempt(self):
        claim = dict(iss=access.ISSUER, aud=access.EXCHANGE, sub=self.prepared["subject"],
                     repository=access.REPOSITORY, repository_id="889549186", repository_owner_id="52351969",
                     ref="refs/heads/main", sha="a" * 40, event_name="workflow_dispatch", run_id="123",
                     run_attempt="1", exp=access.utc() + 300)
        self.fetch.return_value = json.dumps(dict(value=unsigned(**claim)))
        self.assertEqual(unsigned(**claim), access.assertion())
        for change in (dict(sub="other"), dict(repository_id="13"), dict(run_attempt="2"), dict(exp=0)):
            self.fetch.return_value = json.dumps(dict(value=unsigned(**(claim | change))))
            with self.assertRaises(ValueError):
                access.assertion()
        self.fetch.reset_mock()
        with patch.dict(os.environ, ACTIONS_ID_TOKEN_REQUEST_URL="https://example.org/oidc"), self.assertRaises(ValueError):
            access.assertion()
        self.fetch.assert_not_called()
        with patch.dict(os.environ, GITHUB_REF="refs/tags/v1.0.0-pre.1", GITHUB_EVENT_NAME="push"):
            self.assertTrue(access.subject().endswith(":ref:refs/tags/v1.0.0-pre.1"))
        for event in ("pull_request", "pull_request_target", "workflow_run", "push"):
            with patch.dict(os.environ, GITHUB_EVENT_NAME=event), self.assertRaises(ValueError):
                access.subject()

    def grant(self, role, tenant, identity):
        now = access.utc()
        token = unsigned(iss=f"https://sts.windows.net/{tenant}/", tid=tenant, oid=identity["principal"],
                         appid=identity["client"], aud=AUDIENCES[role], nbf=now - 10, exp=now + 3600)
        return dict(token=token, client=identity["client"], principal=identity["principal"], expires=now + 3600)

    def test_exchange_rejects_a_data_token_for_the_wrong_role(self):
        token = self.grant("bus", self.scope.tenant, self.identities["bus"])["token"]
        self.fetch.return_value = json.dumps(dict(access_token=token))
        with patch.object(access, "assertion", return_value="synthetic"):
            result = access.exchange("bus", self.scope.tenant, self.identities["bus"])
            self.assertEqual(token, result["token"])
            with self.assertRaises(ValueError):
                access.exchange("tables", self.scope.tenant, self.identities["tables"])

    def test_probe_receives_only_its_role_and_never_sends_admin_to_candidate(self):
        with patch.object(access, "control", return_value=self.active), patch.object(
                access, "exchange", side_effect=self.grant), patch("azure_handoff.encrypt") as encrypt:
            access.authorize(self.record, self.outputs)
        probes = self.capture.call_args_list
        self.assertEqual(["setup", "runtime", "schema"], [p.args[-1] for p in probes])
        for probe in probes:
            env = probe.kwargs["env"]
            self.assertNotIn("ACTIONS_ID_TOKEN_REQUEST_TOKEN", env)
            self.assertEqual(self.identities["sql_" + probe.args[-1]]["client"], env["ROUTE66_LIVE_SQL_CLIENT_ID"])
        self.assertEqual(CANDIDATE, set(encrypt.call_args.args[1]["grants"]))

    def test_targets_and_grants_are_reverified_before_handoff(self):
        with patch.object(access, "control", side_effect=[self.active, self.clean]), patch.object(
                access, "exchange", side_effect=self.grant), patch("azure_handoff.encrypt") as encrypt:
            for change in (dict(sql_server="invalid"), dict(storage_account_id="invalid"), dict(extra="value")):
                with self.assertRaises(ValueError):
                    access.authorize(self.record, self.outputs | change)
            self.capture.assert_not_called()
            with self.assertRaises(ValueError):
                access.authorize(self.record, self.outputs)
            encrypt.assert_not_called()

    def test_revoke_requires_exact_current_and_historical_absence_evidence(self):
        with patch.object(access, "control", return_value=self.clean) as read:
            access.revoke(self.record)
            self.assertEqual((self.scope, "records/ci-123-1.json"), read.call_args.args)
        for change in (dict(phase="reserved"), dict(candidate="f" * 40), dict(identities=None),
                       dict(grants={"tables": "leftover"}), dict(verified_absent=False)):
            with patch.object(access, "control", return_value=self.clean | change), self.assertRaises(ValueError):
                access.verify_clean(self.record)
        with patch.object(access, "control") as read:
            access.verify_clean(dict(self.record, operation="plan", phase="clean"))
            read.assert_not_called()

    def test_cleanup_retry_after_pointer_advances_requires_the_original_absence_record(self):
        successor = dict(deployment="ci-124-1", candidate="c" * 40, phase="reserved")
        closed = self.clean | successor | dict(phase="clean")
        for pointer, history in ((successor, None), (closed, closed)):
            with self.subTest(phase=pointer["phase"]), patch.object(
                    access, "control", side_effect=[pointer, history, self.clean, pointer]) as read:
                access.revoke(self.record)
                self.assertEqual(["active.json", "records/ci-124-1.json", "records/ci-123-1.json", "active.json"],
                                 [call.args[1] if len(call.args) > 1 else "active.json" for call in read.call_args_list])
        for original in (None, closed, self.active, dict(self.clean, candidate="d" * 40),
                         dict(self.clean, verified_absent=False)):
            with patch.object(access, "control", side_effect=[successor, None, original]), self.assertRaises(ValueError):
                access.revoke(self.record)

    def test_recovery_checks_disjoint_prepared_identities_even_from_a_different_event(self):
        deployment = "ci-124-1"
        suffix = targets(self.scope.subscription, deployment)["servicebus_namespace"].split(".")[0][-20:]
        identities = {role: dict(name=f"r66-{suffix}-{role.replace('_', '-')}",
                                 client=identifier(n + 100), principal=identifier(n + 200))
                      for n, role in enumerate(AUDIENCES)}
        prepared = dict(self.prepared, deployment=deployment, candidate="c" * 40, identities=identities,
                        subject="repo:late4dtrain@52351969/route66@889549186:ref:refs/tags/v1.0.0-pre.1")
        with patch.dict(os.environ, GITHUB_EVENT_NAME="schedule"), patch.object(
                access, "control", side_effect=[prepared, None, self.clean, prepared]):
            access.revoke(self.record)
        for change in (dict(grants=self.active["grants"]), dict(identities=self.identities),
                       dict(subject="unapproved"), dict(tenant=identifier(42)), dict(phase="active")):
            with self.subTest(change=list(change)), patch.object(
                    access, "control", side_effect=[prepared | change]), self.assertRaises(ValueError):
                access.revoke(self.record)

    def test_conflicting_successor_or_moving_pointer_never_authorizes_recovery(self):
        reserved = dict(deployment="ci-124-1", candidate="c" * 40, phase="reserved")
        for responses in ([{}], [reserved | dict(grants={})], [reserved | dict(deployment="unsafe/path")],
                          [reserved, self.clean], [dict(self.clean, deployment="ci-124-1"), self.clean],
                          [reserved, None, self.clean, self.active]):
            with patch.object(access, "control", side_effect=responses), self.assertRaises(ValueError):
                access.revoke(self.record)
        with patch.object(access, "control", return_value=self.active), patch.object(
                access.time, "monotonic", side_effect=[0, 1, 301]), self.assertRaises(TimeoutError):
            access.revoke(self.record)

    def test_malformed_successor_history_cannot_be_interpreted_as_blob_absence(self):
        reserved = dict(deployment="ci-124-1", candidate="c" * 40, phase="reserved")
        self.scope.request.side_effect = [(json.dumps(reserved).encode(), "1"), (b"null", "2")]
        with self.assertRaises(ValueError):
            access.revoke(self.record)
