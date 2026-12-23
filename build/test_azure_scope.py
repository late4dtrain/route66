"""A generic resource group list alone cannot prove SQL child ownership."""

import json
import unittest
from unittest.mock import patch

import azure_deployment
import azure_scope
from azure_plan import tags
from test_azure_deployment import SETTINGS, SHA, TARGET


class AzureScopeTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(azure_scope.os.environ, SETTINGS))
        self.scope = azure_scope.Scope()
        self.record = azure_deployment.new_record(self.scope)
        self.ids = self.record["resources"]
        self.server = self.ids["sql_server"]
        self.tags = tags(TARGET, SHA, azure_scope.timestamp(self.record["created"]),
                         azure_scope.timestamp(self.record["expires"]))
        self.resources = {
            name: dict(id=rid, tags=self.tags.copy(), location="West Europe", properties={})
            for name, rid in self.ids.items()
        }
        self.resources["namespace"]["properties"] = dict(disableLocalAuth=True, minimumTlsVersion="1.2")
        self.resources["storage"]["properties"] = dict(allowSharedKeyAccess=False, allowBlobPublicAccess=False,
                                                         supportsHttpsTrafficOnly=True, minimumTlsVersion="TLS1_2")
        self.resources["sql_server"]["properties"] = dict(minimalTlsVersion="1.2")
        self.resources["sql_database"].update(sku=dict(tier="Basic"), properties=dict(maxSizeBytes=2 * 1024 ** 3))
        for kind in ("setup", "test"):
            address = SETTINGS["AZURE_SQL_" + kind.upper() + "_IPV4"]
            self.resources[kind + "_firewall"] = dict(id=self.ids[kind + "_firewall"],
                                                      properties=dict(startIpAddress=address, endIpAddress=address))
        self.master = dict(id=self.server + "/databases/master")
        self.databases = dict(value=[self.master, self.resources["sql_database"]])
        self.rules = dict(value=[self.resources[k] for k in ("setup_firewall", "test_firewall")])
        self.admin = dict(properties=dict(sid=self.record["sql_admin_id"], tenantId=self.scope.tenant))
        self.authentication = dict(properties=dict(azureADOnlyAuthentication=True))
        self.inventory = {self.ids[key]: value for key, value in self.resources.items()}
        self.inventory.update({
            self.scope.group_id + "/resources": dict(value=[self.resources["sql_server"], self.master]),
            self.server + "/databases": self.databases,
            self.server + "/firewallRules": self.rules,
            self.server + "/administrators/ActiveDirectory": self.admin,
            self.server + "/azureADOnlyAuthentications/Default": self.authentication,
        })
        self.enterContext(patch.object(self.scope, "management",
                                       side_effect=lambda path, version, **kw: self.inventory[path]))

    def test_group_identity_is_required_but_its_metadata_can_be_in_another_region(self):
        with patch.dict(azure_scope.os.environ, AZURE_TEST_LOCATION="uksouth"):
            scope = azure_scope.Scope()
            account = dict(id=scope.subscription, tenantId=scope.tenant, user=dict(name=scope.client),
                           environmentName="AzureCloud")
            group = dict(id=scope.group_id, location="westeurope")
            with patch.object(azure_scope, "capture", return_value=json.dumps(account).encode()), \
                    patch.object(scope, "management", return_value=group):
                scope.verify()
                group.update(id=scope.group_id + "-other", location="uksouth")
                with self.assertRaises(ValueError):
                    scope.verify()

    def test_every_regional_resource_must_match_the_record_even_after_the_setting_changes(self):
        with patch.dict(azure_scope.os.environ, AZURE_TEST_LOCATION="uksouth"):
            changed = azure_scope.Scope()
            with patch.object(changed, "management", self.scope.management):
                self.assertEqual(set(self.ids), changed.inventory(self.record))
                for key in ("namespace", "storage", "sql_server", "sql_database"):
                    with self.subTest(key=key), patch.dict(self.resources[key], location="UK South"), \
                            self.assertRaises(ValueError):
                        changed.inventory(self.record)

    def test_service_managed_master_is_not_a_target_and_parents_are_not_sufficient(self):
        self.assertEqual(set(self.ids), self.scope.inventory(self.record))
        self.databases["value"].pop()
        self.assertEqual(set(self.ids) - {"sql_database"}, self.scope.inventory(self.record))
        self.databases["value"].append(dict(id=self.server + "/databases/other"))
        with self.assertRaisesRegex(ValueError, "Unexpected SQL child"):
            self.scope.inventory(self.record)

    def test_post_apply_waits_for_database_list_to_include_new_child(self):
        with patch.object(self.scope, "_inventory", side_effect=[{"sql_server"}, set(self.ids)]), \
                patch.object(azure_scope.time, "sleep") as sleep:
            self.assertEqual(set(self.ids), self.scope.inventory(self.record, complete=True))
            sleep.assert_called_once_with(10)

    def test_partial_lists_duplicates_wrong_tags_or_foreign_rules_cannot_be_destroyed(self):
        for target, update in (
            (self.databases, dict(nextLink="another-page")),
            (self.rules, dict(value=self.rules["value"] * 2)),
            (self.rules, dict(value=[dict(id=self.server + "/firewallRules/other")])),
            (self.resources["sql_database"], dict(tags=self.tags | dict(revision="f" * 40))),
            (self.resources["sql_database"], dict(id=self.server + "-other/databases/route66_tests")),
            (self.resources["setup_firewall"]["properties"], dict(endIpAddress="9.9.9.9")),
            (self.resources["test_firewall"]["properties"], dict(startIpAddress="0.0.0.0", endIpAddress="0.0.0.0")),
        ):
            with self.subTest(update=update), patch.dict(target, update), self.assertRaises(ValueError):
                self.scope.inventory(self.record)

    def test_actual_service_settings_are_verified_before_handoff(self):
        self.scope.verify_services(self.record)
        for target, update in (
            (self.resources["namespace"]["properties"], dict(disableLocalAuth=False)),
            (self.resources["storage"]["properties"], dict(allowSharedKeyAccess=True)),
            (self.resources["storage"]["properties"], dict(allowBlobPublicAccess=True)),
            (self.resources["sql_server"]["properties"], dict(minimalTlsVersion="1.0")),
            (self.admin["properties"], dict(sid="unapproved")),
            (self.admin["properties"], dict(tenantId="other")),
            (self.authentication["properties"], dict(azureADOnlyAuthentication=False)),
            (self.resources["sql_database"]["properties"], dict(maxSizeBytes=3 * 1024 ** 3)),
            (self.resources["sql_database"]["sku"], dict(tier="Premium")),
        ):
            with self.subTest(update=update), patch.dict(target, update), self.assertRaises(ValueError):
                self.scope.verify_services(self.record)

    def test_neighboring_blobs_and_state_writes_are_not_available_to_the_record_client(self):
        with patch.object(self.scope, "request") as request:
            for key in ("../other", "records/../active.json", "records/ci-1-1.json?x", "ci-1-1.tfstate?comp=lease",
                        "ci-01-1.tfstate", "other.tfstate", "/root.tfstate", "ci-1-1.tfstate/../../other"):
                with self.subTest(key=key), self.assertRaises(ValueError):
                    self.scope.read(key)
            with self.assertRaises(ValueError):
                self.scope.write("ci-1-1.tfstate", {})
            request.assert_not_called()

    def test_assignment_errors_cannot_prove_resource_absence(self):
        scope = azure_scope.Scope()
        scope.tokens[azure_scope.ARM] = (azure_scope.utc() + 300, "synthetic")
        with patch.object(azure_scope.http.client, "HTTPSConnection") as connection:
            response = connection.return_value.getresponse.return_value
            response.status = 404
            response.read.return_value = b'{"error":{"code":"RoleAssignmentDoesNotExist"}}'
            path = self.ids["namespace"] + "/providers/Microsoft.Authorization/roleAssignments/"
            assignment = path + SETTINGS["AZURE_SQL_ADMIN_ID"]
            for resource in (self.server, self.ids["namespace"], assignment):
                with self.subTest(resource=resource), self.assertRaises(ValueError):
                    scope.management(resource, "2022-04-01", missing=True)
