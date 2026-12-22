"""Limit a saved Terraform plan to the temporary Azure resources in one trusted run record."""

import hashlib
import re
from datetime import datetime, timedelta


ADDRESSES = {
    "namespace": "azurerm_servicebus_namespace.tests",
    "rule": "azurerm_servicebus_namespace_authorization_rule.tests",
    "storage": "azurerm_storage_account.tests",
}
_KEYS = {address: key for key, address in ADDRESSES.items()}
_GROUP = "data.azurerm_resource_group.tests"
_AZURERM = "registry.terraform.io/hashicorp/azurerm"
_INPUTS = {
    "subscription_id", "resource_group", "location", "deployment_id",
    "pr_number", "revision", "created_at", "expires_at",
}


def _require(condition):
    if not condition:
        # Both the plan and the recorded IDs are private. Never include values in exceptions.
        raise ValueError("Unexpected Terraform configuration, resource target or action.")


def resource_ids(subscription_id, resource_group, deployment_id):
    """Derive the same targets as main.tf before any state or resource is created."""
    _require(re.fullmatch(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", subscription_id))
    _require(re.fullmatch(r"[A-Za-z0-9_.()-]{1,90}", resource_group) and not resource_group.endswith("."))
    _require(re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", deployment_id))
    scope = f"/subscriptions/{subscription_id}/resourceGroups/{resource_group}/providers"
    seed = f"late4dtrain/route66:{subscription_id}:{deployment_id}"
    suffix = hashlib.sha256(seed.encode()).hexdigest()[:20]
    namespace = f"{scope}/Microsoft.ServiceBus/namespaces/route66-tests-{suffix}"
    return {
        "namespace": namespace,
        "rule": f"{namespace}/authorizationRules/route66-tests",
        "storage": f"{scope}/Microsoft.Storage/storageAccounts/r66t{suffix}",
    }


def tags(deployment_id, pr_number, revision, created_at, expires_at):
    _require(re.fullmatch(r"0|[1-9][0-9]{0,19}", str(pr_number)))
    _require(re.fullmatch(r"[0-9a-f]{40}", revision))
    for timestamp in (created_at, expires_at):
        _require(re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", timestamp))
    lifetime = datetime.fromisoformat(expires_at) - datetime.fromisoformat(created_at)
    _require(timedelta() < lifetime <= timedelta(hours=2))
    return {
        "project": "route66", "purpose": "route66-integration-tests", "run": deployment_id,
        "pr": str(pr_number), "revision": revision, "created_at": created_at, "expires_at": expires_at,
    }


def _configuration(config):
    # Scope creation to the approved provider as new resources have no Azure ID until apply.
    providers = config["provider_config"]
    _require(set(providers) == {"azurerm"} and providers["azurerm"]["full_name"] == _AZURERM)
    expressions = providers["azurerm"]["expressions"]
    _require(expressions["subscription_id"] == {"references": ["var.subscription_id"]})
    _require(expressions["resource_provider_registrations"] == {"constant_value": "none"})
    _require("resource_providers_to_register" not in expressions)
    root = config["root_module"]
    _require(not root.get("module_calls"))
    expected = {*ADDRESSES.values(), _GROUP}
    for item in root["resources"]:
        _require(item["address"] in expected and item["provider_config_key"] == "azurerm")
        _require(not item.get("provisioners"))
        # A precomputed namespace ID alone cannot express Terraform's create and delete ordering.
        if item["address"] == ADDRESSES["rule"]:
            _require(item["depends_on"] == [ADDRESSES["namespace"]])
        expected.remove(item["address"])
    _require(not expected)
    for output in ("servicebus_connection_string", "storage_connection_string"):
        _require(root["outputs"][output]["sensitive"] is True)


def _settings(ids, variables):
    common = {
        "resource_group_name": variables["resource_group"], "location": variables["location"],
        "tags": tags(*(variables[k] for k in ("deployment_id", "pr_number", "revision", "created_at", "expires_at"))),
    }
    return {
        "namespace": common | {"sku": "Standard", "minimum_tls_version": "1.2", "local_auth_enabled": True},
        "rule": {"namespace_id": ids["namespace"], "send": True, "manage": True, "listen": True},
        "storage": common | {
            "account_kind": "StorageV2", "account_tier": "Standard", "account_replication_type": "LRS",
            "min_tls_version": "TLS1_2", "https_traffic_only_enabled": True, "shared_access_key_enabled": True,
            "allow_nested_items_to_be_public": False,
        },
    }


def _target(item):
    _require(item["mode"] == "managed" and item["provider_name"] == _AZURERM)
    _require(not {"previous_address", "module_address", "index", "deposed"} & item.keys())
    _require(item["address"] == f"{item['type']}.{item['name']}")
    return _KEYS[item["address"]]


def _ownership(values, resource_id, settings):
    _require(values["id"].lower() == resource_id.lower())
    _require(values["name"] == resource_id.rsplit("/", 1)[1])
    if "namespace_id" in settings:
        _require(values["namespace_id"].lower() == settings["namespace_id"].lower())
    else:
        _require(values["resource_group_name"].lower() == settings["resource_group_name"].lower())
        _require(values["location"] == settings["location"])
        _require(settings["tags"].items() <= values["tags"].items())


def _existing(plan, mode, ids, settings):
    # Terraform records an already-read group in the refreshed prior state, even on a new deployment.
    prior = plan.get("prior_state", {}).get("values", {}).get("root_module", {})
    _require(not prior.get("child_modules"))
    existing = set()
    group_read = False
    for item in prior.get("resources", []):
        if item["address"] == _GROUP:
            _require(not group_read and item["mode"] == "data" and item["provider_name"] == _AZURERM)
            _require(item["values"]["id"].lower() == ids["namespace"].split("/providers/")[0].lower())
            _require(item["values"]["location"] == settings["namespace"]["location"])
            group_read = True
            continue
        key = _target(item)
        _require(mode == "destroy" and key not in existing)
        _ownership(item["values"], ids[key], settings[key])
        existing.add(key)
    _require(mode != "create" or group_read)

    # Azure may refresh computed fields. A change of ownership must never be treated as harmless drift.
    for item in plan.get("resource_drift", []):
        key = _target(item)
        _require(mode == "destroy" and item["change"]["actions"] in (["update"], ["delete"]))
        _ownership(item["change"]["before"], ids[key], settings[key])
        if item["change"]["actions"] == ["update"]:
            _ownership(item["change"]["after"], ids[key], settings[key])
    return existing


def _validate(plan, mode, variables):
    _require(mode in ("create", "destroy") and set(variables) == _INPUTS)
    _require(re.fullmatch(r"[a-z][a-z0-9]{1,49}", variables["location"]))
    _require(re.fullmatch(r"1\.[0-9]+", plan["format_version"]))
    _require(plan["complete"] is True and plan["errored"] is False)
    _require(not plan.get("deferred_changes") and not plan.get("action_invocations"))
    _require(plan["variables"] == {key: {"value": value} for key, value in variables.items()})
    _configuration(plan["configuration"])
    ids = resource_ids(variables["subscription_id"], variables["resource_group"], variables["deployment_id"])
    settings = _settings(ids, variables)
    existing = _existing(plan, mode, ids, settings)
    affected = set()
    for item in plan.get("resource_changes", []):
        key = _target(item)
        change = item["change"]
        _require(key not in affected and "importing" not in change)
        if mode == "create":
            _require(change["actions"] == ["create"] and change["before"] is None)
            expected = settings[key] | {"name": ids[key].rsplit("/", 1)[1]}
            for field, value in expected.items():
                actual = change["after"][field]
                _require(type(actual) is type(value) and actual == value and not change["after_unknown"].get(field))
            _require(change["after"].get("id") is None)
        else:
            _require(change["actions"] == ["delete"] and change["after"] is None)
            _ownership(change["before"], ids[key], settings[key])
        affected.add(key)
    _require(not affected or plan["applyable"] is True)
    if mode == "create":
        _require(affected == set(ADDRESSES))
    else:
        _require(affected == existing)
        _require("rule" not in affected or "namespace" in affected)
    return affected


def validate_plan(plan, mode, variables):
    """Return the affected resource keys or reject the entire saved plan without leaking its contents."""
    try:
        return _validate(plan, mode, variables)
    except (AttributeError, KeyError, TypeError, ValueError):
        raise ValueError("Terraform plan does not match the trusted run record.") from None
