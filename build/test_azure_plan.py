import unittest
from copy import deepcopy

import azure_plan


# Fixed independently against the pinned Terraform/AzureRM mock-provider plan.
VARIABLES = {
    "subscription_id": "11111111-1111-1111-1111-111111111111",
    "tenant_id": "22222222-2222-2222-2222-222222222222",
    "sql_admin_id": "33333333-3333-3333-3333-333333333333", "sql_admin_login": "test-administrator",
    "sql_setup_ipv4": "8.8.8.8", "sql_test_ipv4": "9.9.9.9",
    "resource_group": "rg-tests", "location": "westeurope", "deployment_id": "ci-123-1",
    "pr_number": "17", "revision": "a" * 40,
    "created_at": "2026-12-01T10:00:00Z", "expires_at": "2026-12-01T12:00:00Z",
}
GROUP = f"/subscriptions/{VARIABLES['subscription_id']}/resourceGroups/rg-tests"
NAMESPACE = GROUP + "/providers/Microsoft.ServiceBus/namespaces/route66-tests-f0898d5f8942b9af1cab"
SERVER = GROUP + "/providers/Microsoft.Sql/servers/route66-sql-f0898d5f8942b9af1cab"
IDS = {
    "namespace": NAMESPACE,
    "storage": GROUP + "/providers/Microsoft.Storage/storageAccounts/r66tf0898d5f8942b9af1cab",
    "sql_server": SERVER, "sql_database": SERVER + "/databases/route66_tests",
    "setup_firewall": SERVER + "/firewallRules/route66-setup",
    "test_firewall": SERVER + "/firewallRules/route66-test",
}
OUTPUTS = {
    "servicebus_namespace_id": NAMESPACE, "storage_account_id": IDS["storage"],
    "sql_server_id": SERVER, "sql_database_id": IDS["sql_database"],
    "servicebus_namespace": "route66-tests-f0898d5f8942b9af1cab.servicebus.windows.net",
    "tables_endpoint": "https://r66tf0898d5f8942b9af1cab.table.core.windows.net",
    "sql_server": "route66-sql-f0898d5f8942b9af1cab.database.windows.net",
    "sql_database": "route66_tests",
}
PROVIDER = "registry.terraform.io/hashicorp/azurerm"
AZAPI = "registry.terraform.io/azure/azapi"
TAGS = {
    "project": "route66", "purpose": "route66-integration-tests", "run": "ci-123-1", "pr": "17",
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


def plan(mode="create", keys=tuple(IDS)):
    group = {
        "address": "data.azurerm_resource_group.tests", "mode": "data", "provider_name": PROVIDER,
        "values": {"id": GROUP, "location": "westeurope"},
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
            ("subscription_id", "private-value"), ("location", "other region"),
            ("tenant_id", "invalid"), ("sql_admin_id", "00000000-0000-0000-0000-000000000000"),
            ("sql_admin_login", "private-value/"), ("sql_setup_ipv4", "0.0.0.0"), ("sql_test_ipv4", "9.9.9.0/24"),
            ("sql_setup_ipv4", "127.0.0.1"), ("sql_test_ipv4", "224.0.0.1"), ("pr_number", "-1"), ("revision", "main"), ("created_at", "unknown"),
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
        for index, amendment in ((0, {"id": "private-value"}), (1, {"parent_id": "other"}), (2, {"tags": {}}),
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
