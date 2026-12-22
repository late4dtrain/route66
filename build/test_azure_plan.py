import unittest
from copy import deepcopy

import azure_plan


# Fixed independently against the pinned Terraform/AzureRM mock-provider plan.
VARIABLES = {
    "subscription_id": "11111111-1111-1111-1111-111111111111",
    "resource_group": "rg-tests", "location": "westeurope", "deployment_id": "ci-123-1",
    "pr_number": "17", "revision": "a" * 40,
    "created_at": "2026-12-01T10:00:00Z", "expires_at": "2026-12-01T12:00:00Z",
}
GROUP = f"/subscriptions/{VARIABLES['subscription_id']}/resourceGroups/rg-tests"
NAMESPACE = GROUP + "/providers/Microsoft.ServiceBus/namespaces/route66-tests-f0898d5f8942b9af1cab"
IDS = {
    "namespace": NAMESPACE, "rule": NAMESPACE + "/authorizationRules/route66-tests",
    "storage": GROUP + "/providers/Microsoft.Storage/storageAccounts/r66tf0898d5f8942b9af1cab",
}
PROVIDER = "registry.terraform.io/hashicorp/azurerm"
COMMON = {
    "location": "westeurope", "resource_group_name": "rg-tests",
    "tags": {
        "project": "route66", "purpose": "route66-integration-tests", "run": "ci-123-1", "pr": "17",
        "revision": "a" * 40, "created_at": "2026-12-01T10:00:00Z", "expires_at": "2026-12-01T12:00:00Z",
    },
}
VALUES = {
    "namespace": COMMON | {"local_auth_enabled": True, "sku": "Standard", "minimum_tls_version": "1.2"},
    "rule": {"listen": True, "manage": True, "send": True, "namespace_id": NAMESPACE},
    "storage": COMMON | {
        "account_kind": "StorageV2", "account_replication_type": "LRS", "account_tier": "Standard",
        "allow_nested_items_to_be_public": False, "https_traffic_only_enabled": True,
        "min_tls_version": "TLS1_2", "shared_access_key_enabled": True,
    },
}


def plan(mode="create", keys=("namespace", "rule", "storage")):
    group = {
        "address": "data.azurerm_resource_group.tests", "mode": "data", "provider_name": PROVIDER,
        "values": {"id": GROUP, "location": "westeurope"},
    }
    prior, changes = [group], []
    for key in keys:
        address = azure_plan.ADDRESSES[key]
        resource = {
            "address": address, "mode": "managed", "name": "tests",
            "type": address.split(".")[0], "provider_name": PROVIDER,
        }
        values = deepcopy(VALUES[key]) | {"name": IDS[key].split("/")[-1]}
        if mode == "create":
            change = {"actions": ["create"], "before": None, "after": values, "after_unknown": {"id": True}}
        else:
            values["id"] = IDS[key]
            prior.append(resource | {"values": deepcopy(values)})
            change = {"actions": ["delete"], "before": values, "after": None, "after_unknown": {}}
        changes.append(resource | {"change": change})
    resources = [{"address": a, "provider_config_key": "azurerm"}
                 for a in [*azure_plan.ADDRESSES.values(), group["address"]]]
    resources[1]["depends_on"] = ["azurerm_servicebus_namespace.tests"]
    return {
        "format_version": "1.2", "complete": True, "errored": False, "applyable": bool(changes),
        "variables": {k: {"value": v} for k, v in VARIABLES.items()},
        "configuration": {
            "provider_config": {"azurerm": {"full_name": PROVIDER, "expressions": {
                "subscription_id": {"references": ["var.subscription_id"]},
                "resource_provider_registrations": {"constant_value": "none"},
            }}},
            "root_module": {
                "resources": resources,
                "outputs": {f"{key}_connection_string": {"sensitive": True} for key in ("servicebus", "storage")},
            },
        },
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
        for keys in (tuple(IDS), ("namespace", "rule"), ("namespace",), ("storage",), ()):
            with self.subTest(keys=keys):
                document = plan("destroy", keys)
                if not keys:
                    del document["prior_state"], document["resource_changes"]
                self.assertEqual(set(keys), azure_plan.validate_plan(document, "destroy", VARIABLES))
        self.reject(plan("destroy", ("rule",)), "destroy")
        self.reject(plan(keys=("namespace", "storage")))
        self.reject(plan("destroy"), "create")
        self.reject(plan(), "destroy")

    def test_unsafe_or_unexpected_inputs_are_rejected(self):
        for key, value in (
            ("deployment_id", "../other"), ("resource_group", "rg/other"),
            ("subscription_id", "private-value"), ("location", "other region"),
            ("pr_number", "-1"), ("revision", "main"), ("created_at", "unknown"),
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
        document["configuration"]["root_module"]["outputs"]["storage_connection_string"]["sensitive"] = False
        self.reject(document)
        document = plan()
        del document["configuration"]["root_module"]["resources"][1]["depends_on"]
        self.reject(document)

    def test_unknown_or_out_of_scope_targets_and_insecure_settings_are_rejected(self):
        for index, amendment in (
            (0, {"name": "private-value"}), (0, {"tags": {}}), (0, {"sku": "Premium"}),
            (1, {"namespace_id": None}), (1, {"namespace_id": "other"}), (1, {"manage": False}),
            (2, {"id": "backend"}), (2, {"resource_group_name": "backend"}), (2, {"location": "eastus"}),
            (2, {"allow_nested_items_to_be_public": True}), (2, {"min_tls_version": "TLS1_0"}),
        ):
            with self.subTest(index=index, amendment=amendment):
                document = plan()
                document["resource_changes"][index]["change"]["after"].update(amendment)
                self.reject(document)

    def test_destroy_requires_ownership_before_and_after_refresh(self):
        for index, amendment in ((0, {"id": "private-value"}), (1, {"namespace_id": "other"}), (2, {"tags": {}})):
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
