"""Require exact ownership of native and transient ACI resources."""

import json
import unittest
from unittest.mock import patch

import azure_deployment
import azure_scope
from azure_plan import tags
from tests.test_azure_deployment import SETTINGS, SHA, TARGET


class AzureScopeTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(azure_scope.os.environ, SETTINGS))
        self.scope = azure_scope.Scope()
        self.record = azure_deployment.new_record(self.scope)
        self.ids = self.record["resources"]
        self.tags = tags(TARGET, SHA, azure_scope.timestamp(self.record["created"]),
                         azure_scope.timestamp(self.record["expires"]))
        self.resources = {
            name: dict(id=rid, tags=self.tags.copy(), location="West Europe", properties={})
            for name, rid in self.ids.items()
        }
        self.resources["namespace"]["properties"] = dict(disableLocalAuth=True, minimumTlsVersion="1.2")
        self.resources["storage"]["properties"] = dict(allowSharedKeyAccess=False, allowBlobPublicAccess=False,
                                                         supportsHttpsTrafficOnly=True, minimumTlsVersion="TLS1_2")
        self.inventory = {self.ids[key]: value for key, value in self.resources.items()}
        self.group = dict(value=list(self.resources.values()))
        self.inventory[self.scope.group_id + "/resources"] = self.group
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
                for key in ("namespace", "storage", "aci"):
                    with self.subTest(key=key), patch.dict(self.resources[key], location="UK South"), \
                            self.assertRaises(ValueError):
                        changed.inventory(self.record)

    def test_partial_lists_wrong_tags_or_foreign_targets_cannot_be_destroyed(self):
        for target, update in (
            (self.group, dict(nextLink="another-page")),
            (self.group, dict(value=[dict(id="other")])),
            (self.resources["aci"], dict(tags=self.tags | dict(revision="f" * 40))),
            (self.resources["aci"], dict(id=self.ids["aci"] + "-other")),
        ):
            with self.subTest(update=update), patch.dict(target, update), self.assertRaises(ValueError):
                self.scope.inventory(self.record)

    def test_actual_service_settings_are_verified_before_handoff(self):
        self.scope.verify_services(self.record)
        for target, update in (
            (self.resources["namespace"]["properties"], dict(disableLocalAuth=False)),
            (self.resources["storage"]["properties"], dict(allowSharedKeyAccess=True)),
            (self.resources["storage"]["properties"], dict(allowBlobPublicAccess=True)),
            (self.resources["namespace"]["properties"], dict(minimumTlsVersion="1.0")),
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
            assignment = path + SETTINGS["ARM_CLIENT_ID"]
            for resource in (self.ids["aci"], self.ids["namespace"], assignment):
                with self.subTest(resource=resource), self.assertRaises(ValueError):
                    scope.management(resource, "2022-04-01", missing=True)
