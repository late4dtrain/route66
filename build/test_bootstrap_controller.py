"""Synthetic operator storage, ARM and Terraform responses. No credentials or network calls."""

import copy
import os
import unittest
import uuid
from unittest.mock import Mock, patch

import azure_access
import bootstrap_controller as controller


INPUTS = dict(subscription_id=str(uuid.UUID(int=1)), tenant_id=str(uuid.UUID(int=2)), test_group="test",
              identity_group="identity", deployment="ci-34-1", candidate="a" * 40, location="westeurope",
              owner_id="52351969", repository_id="889549186", trusted_ref="refs/heads/main")
STATE = INPUTS["deployment"] + ".tfstate"


class Operator:
    subscription, tenant, client = INPUTS["subscription_id"], INPUTS["tenant_id"], str(uuid.UUID(int=3))

    def __init__(self):
        self.policy = controller.approval(INPUTS.copy())
        self.data, self.shared, self.arm = {}, {}, {}
        self.check_targets = Mock()
        self.conflict = False
        self.roles = {k: dict(principal=str(uuid.uuid4()), client=str(uuid.uuid4()), name=v.split("/")[-1])
                      for k, v in self.policy["identities"].items()}

    def blob(self, key, value=None, etag=None, *, public=False):
        store = self.shared if public else self.data
        actual = store.get(key)
        version = str(actual) if actual is not None else None
        if value is None:
            return copy.deepcopy(actual), version
        if version != etag or (self.conflict and key == "active.json"):
            raise ValueError("Lost race")
        store[key] = copy.deepcopy(value)

    def management(self, rid, version, missing=False):
        if missing:
            return self.arm.get(rid)
        return self.arm[rid]

    def output(self):
        return self.data[STATE]["outputs"]["attestation"]["value"]

    def assignments(self, principal):
        return [item for rid, item in self.arm.items() if "/providers/Microsoft.Authorization/roleAssignments/" in rid
                and item["properties"]["principalId"] == principal]

    def applied(self, phase):
        self.arm.clear()
        grants = {}
        resources = []

        def owned(kind, key, rid):
            instance = dict(index_key=key, attributes=dict(id=rid))
            resources.append(dict(mode="managed", type="azurerm_" + kind, name="run", instances=[instance]))

        for key, rid in self.policy["identities"].items():
            owned("user_assigned_identity", key, rid)
            role = self.roles[key]
            props = dict(principalId=role["principal"], clientId=role["client"], tenantId=self.tenant)
            tags = dict(project="route66", run=INPUTS["deployment"], revision=INPUTS["candidate"])
            self.arm[rid] = dict(id=rid, location=INPUTS["location"], tags=tags, properties=props)
            children = rid + "/federatedIdentityCredentials"
            self.arm[children] = dict(value=[])
            if phase == "active":
                owned("federated_identity_credential", key, children + "/github")
                trust = dict(subject=self.policy["subject"], issuer=self.policy["issuer"],
                             audiences=[self.policy["audience"]])
                self.arm[children]["value"].append(dict(id=children + "/github", properties=trust))
        if phase == "active":
            for key, grant in self.policy["grants"].items():
                owned("role_assignment", key, grant["id"])
                props = dict(scope=grant["scope"], principalId=self.roles[grant["role"]]["principal"],
                             principalType="ServicePrincipal",
                             roleDefinitionId="/providers/Microsoft.Authorization/roleDefinitions/" + grant["definition"])
                self.arm[grant["id"]] = dict(id=grant["id"], properties=props)
                grants[key] = grant["id"]
        item = dict(deployment=INPUTS["deployment"], candidate=INPUTS["candidate"], subject=self.policy["subject"],
                    subscription=self.subscription, tenant=self.tenant, phase=phase,
                    identities=copy.deepcopy(self.roles), grants=grants)
        self.data[STATE] = dict(version=4, lineage="fixture", outputs=dict(attestation=dict(value=item)),
                                resources=resources)


class ControllerTests(unittest.TestCase):
    def setUp(self):
        self.operator = Operator()
        controller.execute(self.operator, "reserve")

    def prepared(self):
        self.operator.applied("prepared")
        controller.execute(self.operator, "prepared")

    def test_exact_approval_to_verified_cleanup_and_consumer_compatibility(self):
        op = self.operator
        self.assertEqual("reserved", op.shared["active.json"]["phase"])
        self.assertEqual(op.policy, op.data["approvals/ci-34-1.json"])
        self.prepared()
        record = dict(deployment=INPUTS["deployment"], candidate=INPUTS["candidate"], resources=op.policy["resources"])
        subject = "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
        with patch.object(azure_access, "subject", return_value=subject):
            self.assertEqual(op.roles, azure_access.validate(op, record, op.shared["active.json"], "prepared"))
            controller.execute(op, "authorize")
            op.applied("active")
            controller.execute(op, "active")
            self.assertEqual(op.roles, azure_access.validate(op, record, op.shared["active.json"], "active"))
            self.assertEqual(2, op.check_targets.call_count)
        op.arm.clear()
        op.data[STATE].update(outputs={}, resources=[])
        controller.execute(op, "clean")
        azure_access.clean(op.shared["active.json"], record)
        self.assertEqual(op.shared["active.json"], op.shared["records/ci-34-1.json"])
        with self.assertRaises(ValueError):
            controller.execute(op, "reserve")

    def test_no_role_creation_without_exact_approved_subject_and_administrator(self):
        for change in (dict(trusted_ref="refs/pull/9/merge"), dict(trusted_ref="refs/tags/v*"),
                       dict(owner_id="52351970"), dict(repository_id="889549187"),
                       dict(identity_group="TEST"), dict(owner_id=""), dict(enable_grants=True)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                controller.approval(INPUTS | change)
        with patch.dict(os.environ, GITHUB_ACTIONS="true"), self.assertRaises(ValueError):
            controller.Operator(INPUTS)

    def test_configuration_and_deployment_are_pinned_before_first_apply(self):
        op = self.operator
        op.policy = controller.approval(INPUTS | dict(identity_group="other"))
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")
        op.policy = controller.approval(INPUTS | dict(deployment="ci-34-2"))
        with self.assertRaises(ValueError):
            controller.execute(op, "reserve")

    def test_invalid_arm_observations_prevent_handoff(self):
        op = self.operator
        self.prepared()
        controller.execute(op, "authorize")
        for problem in ("subject", "role", "principal", "scope", "identity", "lineage", "state", "candidate", "expired"):
            with self.subTest(problem=problem), self.assertRaises(ValueError):
                op.applied("active")
                props = op.arm[op.policy["grants"]["setup"]["id"]]["properties"]
                if problem == "subject":
                    rid = op.policy["identities"]["bus"]
                    op.arm[rid + "/federatedIdentityCredentials"]["value"][0]["properties"]["subject"] = "wrong"
                elif problem == "role":
                    props["roleDefinitionId"] = "/providers/Microsoft.Authorization/roleDefinitions/" + str(uuid.uuid4())
                elif problem == "principal":
                    props["principalId"] = op.roles["bus"]["principal"]
                elif problem == "scope":
                    props["scope"] = "/subscriptions/" + op.subscription
                elif problem == "identity":
                    op.output()["identities"]["sql_setup"]["client"] = str(uuid.uuid4())
                elif problem == "lineage":
                    op.data[STATE]["lineage"] = "new"
                elif problem == "state":
                    op.data[STATE]["resources"][0]["instances"][0]["attributes"]["id"] = "/unexpected"
                elif problem == "candidate":
                    op.output()["candidate"] = "b" * 40
                else:
                    op.check_targets.side_effect = ValueError("expired")
                controller.execute(op, "active")
        self.assertEqual("prepared", op.shared["active.json"]["phase"])

    def test_principal_inventory_rejects_unapproved_grants_even_after_identity_removal(self):
        op = self.operator
        extra = f"/subscriptions/{op.subscription}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}"
        principal = op.roles["sql_runtime"]["principal"]
        for action in ("prepared", "authorize", "active", "clean"):
            with self.subTest(action=action):
                if action in ("prepared", "active"):
                    op.applied(action)
                elif action == "clean":
                    op.arm.clear()
                    op.data[STATE].update(outputs={}, resources=[])
                op.arm[extra] = dict(id=extra, properties=dict(principalId=principal))
                before = copy.deepcopy(op.shared)
                with self.assertRaisesRegex(ValueError, "Unexpected role assignment"):
                    controller.execute(op, action)
                self.assertEqual(before, op.shared)
                if action == "authorize":
                    self.assertNotIn("authorized/ci-34-1.json", op.data)
                del op.arm[extra]
                controller.execute(op, action)

    def test_active_requires_complete_consistent_inventory(self):
        op = self.operator
        self.prepared()
        controller.execute(op, "authorize")
        op.applied("active")
        principal = op.roles["bus"]["principal"]
        items = op.assignments(principal)
        wrong = copy.deepcopy(items)
        wrong[0]["properties"]["principalId"] = op.roles["tables"]["principal"]
        for listed in (items[:1], items + items[:1], wrong):
            with self.subTest(listed=listed), patch.object(op, "assignments", wraps=op.assignments) as read:
                read.side_effect = lambda p: listed if p == principal else Operator.assignments(op, p)
                with self.assertRaises(ValueError):
                    controller.execute(op, "active")
                self.assertEqual("prepared", op.shared["active.json"]["phase"])

    def test_assignment_inventory_uses_subscription_and_principal_filter_and_rejects_partial_results(self):
        operator = object.__new__(controller.Operator)
        operator.subscription = self.operator.subscription
        principal = self.operator.roles["sql_setup"]["principal"]
        operator.request = Mock(return_value=(b'{"value":[]}', None))
        self.assertEqual([], operator.assignments(principal))
        operator.request.assert_called_once_with(
            controller.ARM, f"/subscriptions/{operator.subscription}/providers/Microsoft.Authorization/roleAssignments"
            f"?api-version={controller.ROLE_API}&$filter=principalId%20eq%20%27{principal}%27")
        for body in (b'{"value":[],"nextLink":"https://example.org/second-page"}', b'{"value":{}}', b'{}', b'[]'):
            operator.request = Mock(return_value=(body, None))
            with self.subTest(body=body), self.assertRaises(ValueError):
                operator.assignments(principal)
            operator.request.assert_called_once()

    def test_clean_requires_checkpoint_after_preparation_but_allows_an_unused_reservation(self):
        unused = Operator()
        controller.execute(unused, "reserve")
        controller.execute(unused, "clean")
        self.assertEqual("clean", unused.shared["active.json"]["phase"])
        self.prepared()
        op = self.operator
        op.arm.clear()
        op.data[STATE].update(outputs={}, resources=[])
        del op.data["prepared/ci-34-1.json"]
        with self.assertRaisesRegex(ValueError, "Missing identity checkpoint"):
            controller.execute(op, "clean")
        self.assertNotIn("records/ci-34-1.json", op.shared)

    def test_active_requires_preapproval(self):
        self.prepared()
        self.operator.applied("active")
        with self.assertRaises(ValueError):
            controller.execute(self.operator, "active")

    def test_clean_does_not_accept_an_empty_replacement_state(self):
        self.prepared()
        op = self.operator
        op.arm.clear()
        op.data[STATE].update(lineage="changed", resources=[], outputs={})
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")

    def test_target_checks_reject_broad_sql_access_and_stale_resources(self):
        operator = object.__new__(controller.Operator)
        operator.policy = self.operator.policy
        operator.tenant = self.operator.tenant
        operator.inventory = Mock(return_value=set(operator.policy["resources"]))
        operator.verify_services = Mock()
        operator.management = Mock(return_value=dict(tags=dict(
            created_at="2026-01-01T00:00:00Z", expires_at="2026-01-01T02:00:00Z")))
        principal = self.operator.roles["sql_setup"]["principal"]
        with patch.dict(os.environ, AZURE_SQL_SETUP_IPV4="8.8.8.8", AZURE_SQL_TEST_IPV4="1.1.1.1"), \
                patch.object(controller, "utc", return_value=1767225700) as clock:
            operator.check_targets(principal)
            with patch.dict(os.environ, AZURE_SQL_TEST_IPV4="0.0.0.0"), self.assertRaises(ValueError):
                operator.check_targets(principal)
            clock.return_value += 7200
            with self.assertRaises(ValueError):
                operator.check_targets(principal)
            operator.verify_services.assert_called_once()

    def test_partial_recovery_needs_empty_state_and_arm_before_conditional_clean(self):
        op = self.operator
        op.applied("active")
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")
        op.data[STATE].update(outputs={}, resources=[])
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")
        assignment = op.policy["grants"]["sender"]["id"]
        op.arm = {assignment: op.arm[assignment]}
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")
        self.assertNotIn("records/ci-34-1.json", op.shared)
        op.arm.clear()
        op.conflict = True
        with self.assertRaises(ValueError):
            controller.execute(op, "clean")
        self.assertEqual("reserved", op.shared["active.json"]["phase"])
        op.conflict = False
        controller.execute(op, "clean")
        self.assertEqual("clean", op.shared["active.json"]["phase"])

    def test_blob_writes_are_conditional_and_operator_storage_is_separate(self):
        operator = object.__new__(controller.Operator)
        operator.host = "backend.blob.core.windows.net"
        operator.shared, operator.private, operator.subscription = "visible", "state", INPUTS["subscription_id"]
        operator.request = Mock()
        operator.blob("active.json", {"phase": "reserved"}, public=True)
        self.assertEqual("*", operator.request.call_args.args[-1]["If-None-Match"])
        self.assertIn("/visible/route66/", operator.request.call_args.args[1])
        operator.blob("approvals/ci-34-1.json", {"phase": "prepared"}, "version")
        self.assertEqual("version", operator.request.call_args.args[-1]["If-Match"])
        self.assertIn("/state/route66/", operator.request.call_args.args[1])
