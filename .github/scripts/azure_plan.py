"""Limit a saved Terraform plan to the temporary Azure resources in one trusted run record."""

import hashlib
import re
from datetime import datetime, timedelta

from release import ReleaseError, release_version


ADDRESSES = {
    "namespace": "azapi_resource.namespace",
    "storage": "azapi_resource.storage",
}
ACI_API = "2023-05-01"
API_VERSIONS = {"namespace": "2024-01-01", "storage": "2023-05-01"}
LOCATION = r"[a-z][a-z0-9]{1,30}"
_KEYS = {address: key for key, address in ADDRESSES.items()}
_GROUP = "data.azurerm_resource_group.tests"
_AZURERM = "registry.terraform.io/hashicorp/azurerm"
_AZAPI = "registry.terraform.io/azure/azapi"
_GUID = r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}"
_INPUTS = {
    "subscription_id", "resource_group", "location", "deployment_id",
    "revision", "created_at", "expires_at", "release",
    "tenant_id",
}


def _require(condition):
    if not condition:
        # Both the plan and the recorded IDs are private. Never include values in exceptions.
        raise ValueError("Unexpected Terraform configuration, resource target or action.")


def release_slug(release):
    """The exact tag is kept for ownership and hashing, even when the DNS label is shortened."""
    _require(isinstance(release, str) and len(release) <= 256)
    if release != "manual":
        try:
            release_version(release)
        except ReleaseError:
            raise ValueError("Invalid deployment release.") from None
    return re.sub(r"[.-]+", "-", release.lower())[:18].rstrip("-")


def resource_names(subscription_id, deployment_id, release="manual"):
    _require(re.fullmatch(_GUID, subscription_id))
    _require(re.fullmatch(r"ci-[1-9][0-9]{0,19}-[1-9][0-9]{0,19}", deployment_id))
    label = release_slug(release)
    seed = f"late4dtrain/route66:{subscription_id}:{deployment_id}:{release}"
    suffix = hashlib.sha256(seed.encode()).hexdigest()[:20]
    return f"route66-sb-{label}-{suffix}", f"r66t{suffix}", f"route66-aci-{label}-{suffix}"


def resource_ids(subscription_id, resource_group, deployment_id, release="manual"):
    """Derive the same targets as main.tf before any state or resource is created."""
    _require(re.fullmatch(r"[A-Za-z0-9_.()-]{1,90}", resource_group) and not resource_group.endswith("."))
    namespace, storage, aci = resource_names(subscription_id, deployment_id, release)
    scope = f"/subscriptions/{subscription_id}/resourceGroups/{resource_group}/providers"
    return {
        "namespace": f"{scope}/Microsoft.ServiceBus/namespaces/{namespace}",
        "storage": f"{scope}/Microsoft.Storage/storageAccounts/{storage}",
        "aci": f"{scope}/Microsoft.ContainerInstance/containerGroups/{aci}",
    }


def endpoints(ids):
    return {
        "servicebus_namespace_id": ids["namespace"], "storage_account_id": ids["storage"],
        "aci_id": ids["aci"],
        "servicebus_namespace": ids["namespace"].split("/")[-1] + ".servicebus.windows.net",
        "tables_endpoint": "https://" + ids["storage"].split("/")[-1] + ".table.core.windows.net",
    }


def tags(deployment_id, revision, created_at, expires_at, release="manual"):
    release_slug(release)
    _require(re.fullmatch(r"[0-9a-f]{40}", revision))
    for timestamp in (created_at, expires_at):
        _require(re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", timestamp))
    lifetime = datetime.fromisoformat(expires_at) - datetime.fromisoformat(created_at)
    _require(timedelta() < lifetime <= timedelta(hours=2))
    return {
        "project": "route66", "purpose": "route66-integration-tests", "run": deployment_id,
        "revision": revision, "created_at": created_at, "expires_at": expires_at, "release": release,
    }


def _configuration(config, outputs):
    # The trusted root is deliberately small. Neither provider may register
    # new resource types or fall back to the runner's CLI credentials.
    providers = config["provider_config"]
    _require(set(providers) == {"azurerm", "azapi"})
    for key, source in (("azurerm", _AZURERM), ("azapi", _AZAPI)):
        _require(providers[key]["full_name"] == source)
        expressions = providers[key]["expressions"]
        for name in ("subscription_id", "tenant_id"):
            _require(expressions[name] == {"references": ["var." + name]})
        _require(expressions["use_oidc"] == {"constant_value": True})
        _require(expressions["use_cli"] == {"constant_value": False})
        if key == "azapi":
            _require(expressions["skip_provider_registration"] == {"constant_value": True})
        else:
            _require(expressions["resource_provider_registrations"] == {"constant_value": "none"})
            _require("resource_providers_to_register" not in expressions)
    root = config["root_module"]
    _require(not root.get("module_calls"))
    expected = {*ADDRESSES.values(), _GROUP}
    for item in root["resources"]:
        key = _KEYS.get(item["address"])
        provider = "azapi" if key in API_VERSIONS else "azurerm"
        _require(item["address"] in expected and item["provider_config_key"] == provider)
        _require(not item.get("provisioners"))
        expected.remove(item["address"])
    _require(not expected and root["outputs"].keys() == outputs.keys())
    _require(not any(item.get("sensitive") for item in root["outputs"].values()))


def _settings(ids, variables):
    ownership = tags(*(variables[k] for k in ("deployment_id", "revision", "created_at", "expires_at", "release")))
    common = {"location": variables["location"], "tags": ownership}
    arm = common | {"parent_id": ids["namespace"].split("/providers/")[0], "response_export_values": ["id"]}
    return {
        "namespace": arm | {
            "type": "Microsoft.ServiceBus/namespaces@" + API_VERSIONS["namespace"],
            "body": {
                "sku": {"name": "Standard", "tier": "Standard"},
                "properties": {"disableLocalAuth": True, "minimumTlsVersion": "1.2"},
            },
        },
        "storage": arm | {
            "type": "Microsoft.Storage/storageAccounts@" + API_VERSIONS["storage"],
            "body": {
                "kind": "StorageV2", "sku": {"name": "Standard_LRS"},
                "properties": {"allowSharedKeyAccess": False, "allowBlobPublicAccess": False,
                               "supportsHttpsTrafficOnly": True, "minimumTlsVersion": "TLS1_2"},
            },
        },
    }


def _target(item):
    _require(not {"previous_address", "module_address", "index", "deposed"} & item.keys())
    _require(item["address"] == f"{item['type']}.{item['name']}")
    key = _KEYS[item["address"]]
    provider = _AZAPI if key in API_VERSIONS else _AZURERM
    _require(item["mode"] == "managed" and item["provider_name"] == provider)
    return key


def _ownership(values, resource_id, settings):
    _require(values["id"].lower() == resource_id.lower())
    _require(values["name"] == resource_id.rsplit("/", 1)[1])
    _require(values["parent_id"].lower() == settings["parent_id"].lower())
    _require(values["location"] == settings["location"])
    _require(settings["tags"].items() <= values["tags"].items())


def _unknown(value):
    # Nested blocks produce [{}] even when every attribute is known.
    if isinstance(value, dict):
        return any(_unknown(item) for item in value.values())
    if isinstance(value, list):
        return any(_unknown(item) for item in value)
    return value is not False and value is not None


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
            # The group's region controls metadata storage. Only managed resources must match the run.
            _require(re.fullmatch(LOCATION, item["values"]["location"].replace(" ", "").lower()))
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
    _require(re.fullmatch(LOCATION, variables["location"]))
    _require(re.fullmatch(r"1\.[0-9]+", plan["format_version"]))
    _require(plan["complete"] is True and plan["errored"] is False)
    _require(not plan.get("deferred_changes") and not plan.get("action_invocations"))
    _require(plan["variables"] == {key: {"value": value} for key, value in variables.items()})
    _require(re.fullmatch(_GUID, variables["tenant_id"]) and int(variables["tenant_id"].replace("-", ""), 16))
    ids = resource_ids(variables["subscription_id"], variables["resource_group"], variables["deployment_id"],
                       variables["release"])
    outputs = endpoints(ids)
    _configuration(plan["configuration"], outputs)
    changes = plan.get("output_changes", {})
    _require(set(changes) <= set(outputs))
    if mode == "create":
        _require(changes.keys() == outputs.keys())
    for name, change in changes.items():
        if mode == "create":
            _require(change["actions"] == ["create"] and change["after"] == outputs[name]
                     and not change["after_unknown"] and not change["after_sensitive"])
        else:
            _require(change["actions"] == ["delete"] and change["before"] == outputs[name] and change["after"] is None)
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
                _require(type(actual) is type(value) and actual == value and not _unknown(change["after_unknown"].get(field)))
            after = change["after"]
            _require(after.get("id") is None and not after.get("identity"))
        else:
            _require(change["actions"] == ["delete"] and change["after"] is None)
            _ownership(change["before"], ids[key], settings[key])
        affected.add(key)
    _require(not affected or plan["applyable"] is True)
    if mode == "create":
        _require(affected == set(ADDRESSES))
    else:
        _require(affected == existing)
    return affected


def validate_plan(plan, mode, variables):
    """Return the affected resource keys or reject the entire saved plan without leaking its contents."""
    try:
        return _validate(plan, mode, variables)
    except (AttributeError, KeyError, TypeError, ValueError):
        raise ValueError("Terraform plan does not match the trusted run record.") from None
