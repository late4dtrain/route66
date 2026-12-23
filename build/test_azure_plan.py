import unittest
from copy import deepcopy
from unittest.mock import patch

import azure_plan
import live_identity


# Fixed independently against the pinned Terraform/AzureRM mock-provider plan.
VARIABLES = {
    "subscription_id": "11111111-1111-1111-1111-111111111111",
    "tenant_id": "22222222-2222-2222-2222-222222222222",
    "sql_admin_id": "33333333-3333-3333-3333-333333333333", "sql_admin_login": "test-administrator",
    "sql_setup_ipv4": "8.8.8.8", "sql_test_ipv4": "9.9.9.9",
    "resource_group": "rg-tests", "location": "westeurope", "deployment_id": "ci-123-1",
    "revision": "a" * 40, "release": "manual",
    "created_at": "2026-12-01T10:00:00Z", "expires_at": "2026-12-01T12:00:00Z",
}
GROUP = f"/subscriptions/{VARIABLES['subscription_id']}/resourceGroups/rg-tests"
NAMESPACE = GROUP + "/providers/Microsoft.ServiceBus/namespaces/route66-sb-manual-a687a097b387d0443141"
SERVER = GROUP + "/providers/Microsoft.Sql/servers/route66-sql-manual-a687a097b387d0443141"
IDS = {
    "namespace": NAMESPACE,
    "storage": GROUP + "/providers/Microsoft.Storage/storageAccounts/r66ta687a097b387d0443141",
    "sql_server": SERVER, "sql_database": SERVER + "/databases/route66_tests",
    "setup_firewall": SERVER + "/firewallRules/route66-setup",
    "test_firewall": SERVER + "/firewallRules/route66-test",
}
OUTPUTS = {
    "servicebus_namespace_id": NAMESPACE, "storage_account_id": IDS["storage"],
    "sql_server_id": SERVER, "sql_database_id": IDS["sql_database"],
    "servicebus_namespace": "route66-sb-manual-a687a097b387d0443141.servicebus.windows.net",
    "tables_endpoint": "https://r66ta687a097b387d0443141.table.core.windows.net",
    "sql_server": "route66-sql-manual-a687a097b387d0443141.database.windows.net",
    "sql_database": "route66_tests",
}
PROVIDER = "registry.terraform.io/hashicorp/azurerm"
AZAPI = "registry.terraform.io/azure/azapi"
TAGS = {
    "project": "route66", "purpose": "route66-integration-tests", "run": "ci-123-1", "release": "manual",
    "revision": "a" * 40, "created_at": "2026-12-01T10:00:00Z", "expires_at": "2026-12-01T12:00:00Z",
}
COMMON = {"location": "westeurope", "parent_id": GROUP, "response_export_values": ["id"], "tags": TAGS}
VALUES = {
    "namespace": COMMON | {
        "type": "Microsoft.ServiceBus/namespaces@2024-01-01",
        "body": {"sku": {"name": "Standard", "tier": "Standard"},
                 "properties": {"disableLocalAuth": True, "minimumTlsVersion": "1.2"}},
    },
    "storage": COMMON | {
        "type": "Microsoft.Storage/storageAccounts@2023-05-01",
        "body": {"kind": "StorageV2", "sku": {"name": "Standard_LRS"},
                 "properties": {"allowSharedKeyAccess": False, "allowBlobPublicAccess": False,
                                "supportsHttpsTrafficOnly": True, "minimumTlsVersion": "TLS1_2"}},
    },
    "sql_server": {
        "location": "westeurope", "resource_group_name": "rg-tests", "tags": TAGS, "version": "12.0",
        "azuread_administrator": [{"azuread_authentication_only": True, "tenant_id": VARIABLES["tenant_id"],
                                    "login_username": "test-administrator", "object_id": VARIABLES["sql_admin_id"]}],
        "minimum_tls_version": "1.2", "public_network_access_enabled": True,
    },
    "sql_database": {"tags": TAGS, "server_id": SERVER, "sku_name": "Basic", "max_size_gb": 2,
                     "storage_account_type": "Local"},
    "setup_firewall": {"server_id": SERVER, "start_ip_address": "8.8.8.8", "end_ip_address": "8.8.8.8"},
    "test_firewall": {"server_id": SERVER, "start_ip_address": "9.9.9.9", "end_ip_address": "9.9.9.9"},
}


def plan(mode="create", keys=tuple(IDS), *, group_location="westeurope"):
    group = {
        "address": "data.azurerm_resource_group.tests", "mode": "data", "provider_name": PROVIDER,
        "values": {"id": GROUP, "location": group_location},
    }
    prior, changes = [group], []
    for key in keys:
        address = azure_plan.ADDRESSES[key]
        resource = {
            "address": address, "mode": "managed", "name": address.split(".")[1],
            "type": address.split(".")[0], "provider_name": AZAPI if address.startswith("azapi") else PROVIDER,
        }
        values = deepcopy(VALUES[key]) | {"name": IDS[key].split("/")[-1]}
        if mode == "create":
            change = {"actions": ["create"], "before": None, "after": values, "after_unknown": {"id": True}}
        else:
            values["id"] = IDS[key]
            prior.append(resource | {"values": deepcopy(values)})
            change = {"actions": ["delete"], "before": values, "after": None, "after_unknown": {}}
        changes.append(resource | {"change": change})
    resources = [{"address": a, "expressions": {},
                  "provider_config_key": "azapi" if a.startswith("azapi") else "azurerm"}
                 for a in [*azure_plan.ADDRESSES.values(), group["address"]]]
    for item in resources[3:6]:
        item["depends_on"] = ["azurerm_mssql_server.tests"]
    auth = {
        "subscription_id": {"references": ["var.subscription_id"]},
        "tenant_id": {"references": ["var.tenant_id"]},
        "use_cli": {"constant_value": False}, "use_oidc": {"constant_value": True},
    }
    return {
        "format_version": "1.2", "complete": True, "errored": False, "applyable": bool(changes),
        "variables": {k: {"value": v} for k, v in VARIABLES.items()},
        "configuration": {
            "provider_config": {
                "azurerm": {"full_name": PROVIDER, "expressions": auth | {
                    "resource_provider_registrations": {"constant_value": "none"}}},
                "azapi": {"full_name": AZAPI, "expressions": auth | {
                    "skip_provider_registration": {"constant_value": True}}},
            },
            "root_module": {
                "resources": resources, "outputs": {name: {} for name in OUTPUTS},
            },
        },
        "output_changes": {
            name: {"actions": ["create"], "after": value, "after_unknown": False, "after_sensitive": False}
            for name, value in OUTPUTS.items()
        } if mode == "create" else {},
        "prior_state": {"values": {"root_module": {"resources": prior}}},
        "resource_changes": changes,
    }


class AzurePlanTests(unittest.TestCase):
    def reject(self, document, mode="create", variables=VARIABLES):
        with self.assertRaises(ValueError) as error:
            azure_plan.validate_plan(document, mode, variables)
        self.assertNotIn("private-value", str(error.exception))

    def test_targets_match_the_mock_plan_and_change_with_attempt_and_subscription(self):
        def targets(attempt="ci-123-1", subscription=VARIABLES["subscription_id"]):
            return azure_plan.resource_ids(subscription, "rg-tests", attempt)

        self.assertEqual(IDS, targets())
        for other in (targets("ci-123-2"), targets(subscription="22222222-2222-2222-2222-222222222222")):
            self.assertNotEqual(NAMESPACE.split("/")[-1], other["namespace"].split("/")[-1])
            self.assertRegex(other["storage"].split("/")[-1], r"^r66t[a-f0-9]{20}$")
        self.assertEqual(set(IDS), azure_plan.validate_plan(plan(), "create", VARIABLES))

    def test_all_clients_use_the_same_release_names_as_the_terraform_mock(self):
        subscription = VARIABLES["subscription_id"]
        for release, label, suffix in (
            ("manual", "manual", "a687a097b387d0443141"),
            ("v0.0.1-pre.1", "v0-0-1-pre-1", "2387bd7c7a12d3a0aba7"),
            ("v1.0.0", "v1-0-0", "c29686dc4034663581c3"),
            ("v65534.65534.65534", "v65534-65534-65534", "3b2aa3a7c321c01a96ec"),
            ("v1.2.3-a--B----.Long-PRERELEASE.1", "v1-2-3-a-b-long-pr", "4f9d2ad2339ea0bbd719"),
            ("v1.2.3-a----b---.Long-PRERELEASE.2", "v1-2-3-a-b-long-pr", "7a760f4aba8084104815"),
        ):
            with self.subTest(release=release):
                ids = azure_plan.resource_ids(subscription, "rg-tests", "ci-123-1", release)
                hosts = live_identity.targets(subscription, "ci-123-1", release)
                self.assertEqual(f"route66-sb-{label}-{suffix}.servicebus.windows.net", hosts["servicebus_namespace"])
                self.assertEqual(f"route66-sql-{label}-{suffix}.database.windows.net", hosts["sql_server"])
                self.assertEqual(f"https://r66t{suffix}.table.core.windows.net", hosts["tables_endpoint"])
                self.assertEqual(hosts, {key: azure_plan.endpoints(ids)[key] for key in hosts})
                retry = live_identity.targets(subscription, "ci-123-2", release)
                for key in ("servicebus_namespace", "sql_server", "tables_endpoint"):
                    self.assertNotEqual(hosts[key], retry[key])
                tags = azure_plan.tags("ci-123-1", "a" * 40, VARIABLES["created_at"], VARIABLES["expires_at"], release)
                self.assertEqual(release, tags["release"])
        self.assertEqual("v1-2-3-abcdefghij", azure_plan.release_slug("v1.2.3-abcdefghij.-x"))
        self.assertEqual(18, len(azure_plan.release_slug("v1.2.3-" + "x" * 249)))

    def test_release_binding_cannot_be_inferred_from_an_incoming_manifest(self):
        deployment, release = "ci-123-1", "v1.2.3-BETA.1"
        subscription = VARIABLES["subscription_id"]
        manifest = dict(version=2, deployment=deployment, subscription=subscription, tenant=VARIABLES["tenant_id"],
                        targets=live_identity.targets(subscription, deployment, release),
                        grants={k: dict(principal=k, client=k) for k in live_identity.CANDIDATE})
        with patch.object(live_identity, "validate_grant"):
            live_identity.validate_manifest(manifest, deployment, release)
            for other in ("manual", "v1.2.3-beta.1", "v1.2.3"):
                with self.subTest(other=other), self.assertRaises(ValueError):
                    live_identity.validate_manifest(manifest, deployment, other)

    def test_release_mismatch_blocks_create_and_destroy(self):
        for mode in ("create", "destroy"):
            document = plan(mode)
            document["variables"]["release"]["value"] = "v1.0.0"
            self.reject(document, mode, VARIABLES | {"release": "v1.0.0"})
            document = plan(mode)
            target = "after" if mode == "create" else "before"
            document["resource_changes"][0]["change"][target]["tags"]["release"] = "v1.0.0"
            self.reject(document, mode)

    def test_group_metadata_can_be_elsewhere_but_workload_region_and_group_id_are_pinned(self):
        for mode, side in (("create", "after"), ("destroy", "before")):
            with self.subTest(mode=mode):
                for location in ("uksouth", "UK South"):
                    document = plan(mode, group_location=location)
                    self.assertEqual(set(IDS), azure_plan.validate_plan(document, mode, VARIABLES))
                self.reject(plan(mode, group_location=""), mode)
                document = plan(mode, group_location="uksouth")
                document["prior_state"]["values"]["root_module"]["resources"][0]["values"]["id"] = GROUP + "-other"
                self.reject(document, mode)
                for key in ("namespace", "storage", "sql_server"):
                    with self.subTest(resource=key):
                        document = plan(mode, group_location="uksouth")
                        document["resource_changes"][list(IDS).index(key)]["change"][side]["location"] = "uksouth"
                        self.reject(document, mode)

    def test_partial_teardown_only_includes_resources_in_refreshed_state(self):
        for keys in (tuple(IDS), ("sql_server", "sql_database"), ("sql_server", "test_firewall"), ("namespace",), ("storage",), ()):
            with self.subTest(keys=keys):
                document = plan("destroy", keys)
                if not keys:
                    del document["prior_state"], document["resource_changes"]
                self.assertEqual(set(keys), azure_plan.validate_plan(document, "destroy", VARIABLES))
        self.reject(plan("destroy", ("setup_firewall",)), "destroy")
        self.reject(plan(keys=("namespace", "storage")))
        self.reject(plan("destroy"), "create")
        self.reject(plan(), "destroy")

    def test_unsafe_or_unexpected_inputs_are_rejected(self):
        for key, value in (
            ("deployment_id", "../other"), ("resource_group", "rg/other"),
            ("release", "Manual"), ("release", "v01.2.3"), ("release", "v1.2.3-alpha.01"),
            ("release", "v1.2.3+metadata"), ("release", "v1.2.65535"), ("release", "v1.2.3-" + "x" * 250),
            ("release", "v1.2.3\n"), ("release", "v1.2.3/rc"), ("release", None),
            ("subscription_id", "private-value"), ("location", "other region"),
            ("tenant_id", "invalid"), ("sql_admin_id", "00000000-0000-0000-0000-000000000000"),
            ("sql_admin_login", "private-value/"), ("sql_setup_ipv4", "0.0.0.0"), ("sql_test_ipv4", "9.9.9.0/24"),
            ("sql_setup_ipv4", "127.0.0.1"), ("sql_test_ipv4", "224.0.0.1"), ("sql_setup_ipv4", "9.9.9.9"),
            ("revision", "main"), ("created_at", "unknown"),
            ("expires_at", "2026-12-01T12:00:01Z"), ("expires_at", VARIABLES["created_at"]),
        ):
            with self.subTest(key=key):
                self.reject(plan(), variables=VARIABLES | {key: value})
                document = plan()
                document["variables"][key]["value"] = value
                self.reject(document, variables=VARIABLES | {key: value})

    def test_incomplete_aliased_imported_or_replaced_resources_are_rejected(self):
        for amendment in ({"complete": False}, {"errored": True}, {"applyable": False}, {"format_version": "2.0"},
                          {"deferred_changes": [{}]}, {"action_invocations": [{}]}, {"resource_changes": None}):
            self.reject(plan() | amendment)
        for amendment in ({"address": "azurerm_resource_group.tests"}, {"mode": "data"}, {"index": 0},
                          {"previous_address": "private-value"}, {"provider_name": "other"}, {"deposed": "1"}):
            document = plan()
            document["resource_changes"][0].update(amendment)
            self.reject(document)
        for amendment in ({"actions": ["update"]}, {"actions": ["delete", "create"]}, {"importing": {}},
                          {"before": {}}, {"actions": ["no-op"]}, {"after_unknown": {"name": True}}):
            document = plan()
            document["resource_changes"][0]["change"].update(amendment)
            self.reject(document)
        document = plan()
        document["resource_changes"].append(document["resource_changes"][0])
        self.reject(document)

    def test_provider_group_and_output_scope_must_match(self):
        document = plan()
        document["configuration"]["provider_config"]["azurerm"]["expressions"]["subscription_id"] = {
            "constant_value": "private-value",
        }
        self.reject(document)
        document = plan()
        document["prior_state"]["values"]["root_module"]["resources"][0]["values"]["id"] = "other"
        self.reject(document)
        document = plan()
        document["configuration"]["root_module"]["outputs"]["storage_connection_string"] = {"sensitive": True}
        self.reject(document)
        document = plan()
        del document["configuration"]["root_module"]["resources"][3]["depends_on"]
        self.reject(document)

    def test_unknown_or_out_of_scope_targets_and_insecure_settings_are_rejected(self):
        for index, amendment in (
            (0, {"name": "private-value"}), (0, {"tags": {}}), (0, {"body": {}}),
            (1, {"parent_id": None}), (1, {"parent_id": "other"}), (1, {"response_export_values": ["*"]}),
            (2, {"id": "backend"}), (2, {"resource_group_name": "backend"}), (2, {"location": "eastus"}),
            (2, {"administrator_login_password": "private-value"}), (2, {"minimum_tls_version": "1.0"}),
            (3, {"sku_name": "Premium"}), (3, {"max_size_gb": 10}), (3, {"server_id": "other"}),
            (4, {"start_ip_address": "0.0.0.0"}), (5, {"end_ip_address": "10.0.0.1"}),
        ):
            with self.subTest(index=index, amendment=amendment):
                document = plan()
                document["resource_changes"][index]["change"]["after"].update(amendment)
                self.reject(document)

    def test_no_keys_passwords_unverified_endpoints_or_ambiguous_admin(self):
        for key, field, value in (("namespace", "disableLocalAuth", False), ("storage", "allowSharedKeyAccess", True)):
            document = plan()
            document["resource_changes"][list(IDS).index(key)]["change"]["after"]["body"]["properties"][field] = value
            self.reject(document)
        document = plan()
        server = document["resource_changes"][2]["change"]
        server["after_unknown"]["azuread_administrator"] = [{}]
        self.assertEqual(set(IDS), azure_plan.validate_plan(document, "create", VARIABLES))
        server["after_unknown"]["azuread_administrator"] = [{"object_id": True}]
        self.reject(document)
        document = plan()
        document["resource_changes"][2]["change"]["after"]["azuread_administrator"][0]["azuread_authentication_only"] = False
        self.reject(document)
        document = plan()
        document["configuration"]["root_module"]["resources"][2]["expressions"]["administrator_login_password_wo"] = {}
        self.reject(document)
        for change in ({"after": "other"}, {"after_unknown": True}, {"after_sensitive": True}):
            document = plan()
            document["output_changes"]["sql_server"].update(change)
            self.reject(document)

    def test_destroy_requires_ownership_before_and_after_refresh(self):
        for index, amendment in ((0, {"id": "private-value"}), (0, {"location": "uksouth"}),
                                 (1, {"parent_id": "other"}), (2, {"tags": {}}),
                                 (3, {"server_id": "other"}), (4, {"end_ip_address": "0.0.0.0"})):
            document = plan("destroy")
            document["resource_changes"][index]["change"]["before"].update(amendment)
            self.reject(document, "destroy")
            document = plan("destroy")
            document["prior_state"]["values"]["root_module"]["resources"][index + 1]["values"].update(amendment)
            self.reject(document, "destroy")
        document = plan("destroy")
        drift = deepcopy(document["resource_changes"][0])
        drift["change"]["actions"] = ["update"]
        drift["change"]["after"] = deepcopy(drift["change"]["before"]) | {"computed_field": "refreshed"}
        document["resource_drift"] = [drift]
        self.assertEqual(set(IDS), azure_plan.validate_plan(document, "destroy", VARIABLES))
        drift["change"]["after"]["tags"].pop("run")
        self.reject(document, "destroy")

    def test_destroy_rejects_a_move_to_the_group_region_before_or_after_refresh(self):
        document = plan("destroy", group_location="uksouth")
        drift = deepcopy(document["resource_changes"][0])
        drift["change"]["actions"] = ["update"]
        drift["change"]["after"] = deepcopy(drift["change"]["before"])
        document["resource_drift"] = [drift]
        for side in ("before", "after"):
            with self.subTest(side=side):
                moved = deepcopy(document)
                moved["resource_drift"][0]["change"][side]["location"] = "uksouth"
                self.reject(moved, "destroy")
