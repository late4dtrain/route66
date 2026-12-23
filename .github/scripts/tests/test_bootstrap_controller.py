import copy
import io
import json
import os
import tempfile
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch
from urllib.parse import unquote

import bootstrap_controller as controller


def guid(n):
    return str(uuid.UUID(int=n))


class BaselineTests(unittest.TestCase):
    def setUp(self):
        keep = {"TMPDIR", "TEMP", "TMP", "SYSTEMROOT"}
        self.enterContext(patch.dict(os.environ, {k: v for k, v in os.environ.items() if k.upper() in keep}, clear=True))
        self.inputs = dict(subscription_id=guid(1), tenant_id=guid(2), location="westeurope",
                           test_group="rg-tests", identity_group="rg-identities", ci_state_group="rg-backend",
                           approved_subjects=list(controller.SUBJECTS.values()))
        self.inventory = {role: dict(client=guid(i), principal=guid(100+i),
                                     name="r66-6c4439a210661959abf2-" + role.replace("_", "-"))
                          for i, role in enumerate(sorted(controller.AUDIENCES), 10)}
        self.inputs["identities"] = self.inventory
        self.account = dict(environmentName="AzureCloud", id=guid(1), tenantId=guid(2), user=dict(type="user"))
        self.cli = self.enterContext(patch.object(controller, "capture", side_effect=self.capture))
        self.operator = controller.Operator(self.inputs)
        self.assignments = {}
        self.definitions = {}
        self.requests = []
        self.resources = dict(value=[])
        self.directory = dict(value=[])
        self.managed = {}
        self.credentials = {}
        self.enterContext(patch.object(controller.Operator, "management", side_effect=self.management))
        self.enterContext(patch.object(controller.Operator, "request", side_effect=self.request))
        scope = self.operator.group_id
        for role, data in self.inventory.items():
            principal = data["principal"]
            self.assignments[principal] = dict(value=[])
            rid = self.operator.identity_group + "/providers/Microsoft.ManagedIdentity/userAssignedIdentities/" + data["name"]
            self.managed[rid] = dict(id=rid, location="West Europe", tags=dict(project="route66", purpose="live-tests", role=role),
                                     properties=dict(clientId=data["client"], principalId=principal, tenantId=guid(2)))
            path = rid + "/federatedIdentityCredentials"
            self.credentials[path] = dict(value=[
                dict(id=path + "/" + name, properties=dict(issuer="https://token.actions.githubusercontent.com",
                     audiences=["api://AzureADTokenExchange"], subject=subject))
                for name, subject in controller.SUBJECTS.items()])
            if role not in controller.PERMISSIONS:
                continue
            seed = "route66/live/" + scope.lower() + "/" + role
            definition = str(uuid.uuid5(uuid.NAMESPACE_URL, seed))
            definition_id = "/subscriptions/" + guid(1) + "/providers/Microsoft.Authorization/roleDefinitions/" + definition
            assignment = str(uuid.uuid5(uuid.NAMESPACE_URL, seed + "/" + principal))
            self.assignments[principal]["value"].append(dict(
                id=scope + "/providers/Microsoft.Authorization/roleAssignments/" + assignment,
                properties=dict(principalId=principal, principalType="ServicePrincipal", scope=scope,
                                roleDefinitionId=definition_id)))
            self.definitions[definition] = dict(
                id=definition_id, properties=dict(type="CustomRole", assignableScopes=[scope],
                                                 permissions=[dict(copy.deepcopy(controller.PERMISSIONS[role]), notActions=[])]))

    def capture(self, *args, **kwargs):
        if args == ("az", "account", "show", "--output", "json"):
            return json.dumps(self.account)
        if args[:5] == ("az", "rest", "--method", "get", "--url"):
            self.assertTrue(args[5].startswith("https://graph.microsoft.com/v1.0/servicePrincipals/"))
            return json.dumps(self.directory)
        self.fail("Unexpected command in the read-only identity audit")

    def management(self, path, version):
        if path == self.operator.group_id + "/resources":
            return self.resources
        self.assertEqual(controller.IDENTITY_API, version)
        if path in self.managed:
            return self.managed[path]
        return self.credentials[path]

    def request(self, host, path):
        self.assertEqual(controller.ARM, host)
        self.requests.append(path)
        if "/roleAssignments?" in path:
            principal = unquote(path).split("'")[1]
            return json.dumps(self.assignments[principal]), None
        return json.dumps(self.definitions[path.split("?")[0].split("/")[-1]]), None

    def assignment(self, role):
        return self.assignments[self.inventory[role]["principal"]]["value"]

    def permission(self, role):
        definition = self.assignment(role)[0]["properties"]["roleDefinitionId"].split("/")[-1]
        return self.definitions[definition]["properties"]["permissions"][0]

    def verify(self):
        controller.verify_assignments(self.operator, self.inventory)

    def test_names_and_automatic_checks_are_scoped_to_the_test_group(self):
        self.verify()
        self.assertEqual(6, len(self.requests))
        self.assertTrue(all(path.startswith(self.operator.group_id + "/providers/Microsoft.Authorization/")
                            for path in self.requests))
        self.assertEqual(1, self.cli.call_count)
        self.assertEqual("r66-6c4439a210661959abf2-tables", controller.identity_name(guid(1), "tables"))
        bus = "Microsoft.ServiceBus/namespaces/"
        self.assertCountEqual([bus + suffix for suffix in (
            "read", "queues/read", "queues/write", "topics/read", "topics/write",
            "topics/subscriptions/read", "topics/subscriptions/write",
            "topics/subscriptions/rules/read", "topics/subscriptions/rules/write",
        )], self.permission("bus_admin")["actions"])
        self.assertEqual([], self.permission("bus")["actions"])
        self.assertEqual(2, len(self.permission("bus")["dataActions"]))
        self.assertEqual(2, len(self.permission("bus_admin")["notDataActions"]))
        for operation in self.permission("tables")["dataActions"]:
            self.assertIn("/tableServices/tables/entities/", operation)

    def test_audit_checks_subscription_and_emits_only_three_identifier_records(self):
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp).resolve() / "baseline.json"
            output = source.with_name("inventory.json")
            source.write_text(json.dumps(self.inputs))
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                self.assertEqual(0, controller.main(["audit", str(source), "--output", str(output)]))
            self.assertNotIn(guid(1), out.getvalue())
            self.assertNotIn("client", out.getvalue())
            self.assertEqual(self.inventory, json.loads(output.read_bytes()))
            if os.name == "posix":
                self.assertEqual(0, output.stat().st_mode & 0o077)
            with patch("sys.stderr", new_callable=io.StringIO):
                self.assertEqual(1, controller.main(["audit", str(source), "--output", str(output)]))
            self.assertEqual(self.inventory, json.loads(output.read_bytes()))
        self.assertEqual(3, len([q for q in self.requests if q.startswith(
            "/subscriptions/" + guid(1) + "/providers/Microsoft.Authorization/roleAssignments?")]))

    def test_reject_invalid_inventory_before_querying_azure(self):
        for change in (dict(client=guid(0)), dict(principal=guid(0)), dict(name="other"), dict(principal=None),
                       dict(client=guid(255).upper()),
                       dict(principal=self.inventory["bus"]["client"]),
                       dict(client=self.inventory["bus_admin"]["client"]), dict(token="private")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                controller.check_inventory(guid(1), self.inventory | {"bus": self.inventory["bus"] | change})
        self.inventory.pop("tables")
        with self.assertRaises(ValueError):
            self.verify()
        self.assertFalse(self.requests)

    def test_reject_new_grants_on_any_identity(self):
        for role, item in self.inventory.items():
            extra = self.assignment(role)
            extra.append(dict(scope="widened"))
            with self.subTest(role=role), self.assertRaises(ValueError):
                self.verify()
            extra.pop()

    def test_no_unknown_owners_types_or_restrictions(self):
        props = self.assignment("bus_admin")[0]["properties"]
        for change in (dict(principalType="User"), dict(principalId=guid(12)),
                       dict(scope=self.operator.identity_group), dict(condition="other"),
                       dict(roleDefinitionId=self.assignment("bus")[0]["properties"]["roleDefinitionId"])):
            with self.subTest(change=change), patch.dict(props, change), self.assertRaises(ValueError):
                self.verify()

    def test_setup_requires_entity_writes_and_rejects_namespace_changes(self):
        rights = self.permission("bus_admin")
        for changes in ([], [a for a in rights["actions"] if not a.endswith("/queues/write")],
                        rights["actions"] + ["Microsoft.ServiceBus/namespaces/write"]):
            with self.subTest(actions=changes), patch.dict(rights, actions=changes), self.assertRaises(ValueError):
                self.verify()

    def test_role_changes_block_before_token_exchange(self):
        for role in controller.PERMISSIONS:
            rights = self.permission(role)
            for field in ("actions", "dataActions", "notActions", "notDataActions"):
                with self.subTest(role=role, field=field), patch.dict(rights, {field: ["*"]}), self.assertRaises(ValueError):
                    self.verify()
        self.permission("bus_admin")["notDataActions"].clear()
        with self.assertRaises(ValueError):
            self.verify()

    def test_reject_broader_scope_and_incomplete_inventory(self):
        props = next(iter(self.definitions.values()))["properties"]
        for changes in (dict(assignableScopes=["/"]), dict(type="BuiltInRole"), dict(permissions=[])):
            with self.subTest(changes=changes), patch.dict(props, changes), self.assertRaises(ValueError):
                self.verify()
        for changes in (dict(value=[]), dict(nextLink="private-url")):
            with patch.dict(self.assignments[self.inventory["bus"]["principal"]], changes), self.assertRaises(ValueError):
                self.verify()

    def test_identity_arm_mismatch_or_occupied_group_blocks_operator(self):
        for changes in (dict(value=[{}]), {"@odata.nextLink": "more"}):
            with patch.dict(self.directory, changes), self.assertRaises(ValueError):
                self.operator.audit()
        for changes in (dict(value=[{}]), dict(nextLink="more")):
            with patch.dict(self.resources, changes), self.assertRaises(ValueError):
                self.operator.audit()
        item = next(iter(self.managed.values()))
        for field in ("clientId", "principalId", "tenantId"):
            with patch.dict(item["properties"], {field: guid(888)}), self.assertRaises(ValueError):
                self.operator.audit()

    def test_only_reviewed_federations_and_no_additional_credentials(self):
        self.assertEqual(self.inventory, self.operator.audit())
        creds = next(iter(self.credentials.values()))
        for key, value in dict(issuer="other", audiences=["other"], subject="repo:other",
                               claimsMatchingExpression="*").items():
            with patch.dict(creds["value"][0]["properties"], {key: value}), self.assertRaises(ValueError):
                self.operator.audit()
        self.inputs["approved_subjects"] = [controller.SUBJECTS["github-main"]]
        with self.assertRaises(ValueError):
            controller.Operator(self.inputs).audit()
        for child in self.credentials.values():
            child["value"].pop()
        self.assertEqual(self.inventory, controller.Operator(self.inputs).audit())

    def test_operator_only_and_distinct_groups(self):
        for change in (dict(test_group="RG-IDENTITIES"), dict(identity_group="RG-BACKEND"), dict(test_group="RG-BACKEND"),
                       dict(test_group="../test"), dict(approved_subjects=[]),
                       dict(approved_subjects=[controller.SUBJECTS["github-release"]]),
                       dict(approved_subjects=[controller.SUBJECTS["github-main"], "*"]),
                       dict(enable_grants=True)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                controller.Operator(self.inputs | change)
        with patch.dict(os.environ, GITHUB_ACTIONS="true"), self.assertRaises(ValueError):
            controller.Operator(self.inputs)
        with patch.dict(self.account, tenantId=guid(3)), self.assertRaises(ValueError):
            controller.Operator(self.inputs)



if __name__ == "__main__":
    unittest.main()
