"""Independent operator attestations. Never run this program in Route66 Actions or from a PR checkout."""

import json
import os
import re
import sys
import uuid
from datetime import datetime
from pathlib import Path
from urllib.parse import quote

from azure_plan import API_VERSIONS, resource_ids, validate_sql
from azure_scope import (ARM, DEPLOYMENT, GUID, OWNER_ID, REPOSITORY_ID, SHA,
                         Scope, capture, require, setting, utc)
from live_identity import AUDIENCES


ROOT = Path(__file__).resolve().parents[1] / "deploy" / "azure" / "bootstrap"
IDENTITY_API = "2023-01-31"
ROLE_API = "2022-04-01"
ROLES = {
    # Grant, target, principal role and immutable Azure built-in role ID.
    "sender": ("namespace", "bus", "69a216fc-b8fb-44d8-bc22-1f3c2cd27a39"),
    "receiver": ("namespace", "bus", "4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0"),
    "setup": ("namespace", "bus_admin", "090c5cfd-751d-490a-894a-3ce6f1109419"),
    "tables": ("storage", "tables", "0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3"),
}


def approval(inputs):
    """Derive all names, scopes and trust from the operator's private, reviewed Terraform inputs."""
    group = r"[-a-zA-Z0-9_().]{1,90}"
    patterns = dict(subscription_id=GUID, tenant_id=GUID, test_group=group, identity_group=group,
                    deployment=DEPLOYMENT, candidate=SHA, location="[a-z][a-z0-9]{1,30}",
                    owner_id=str(OWNER_ID), repository_id=str(REPOSITORY_ID),
                    trusted_ref=r"refs/heads/main|refs/tags/v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?")
    require(set(inputs) == set(patterns) and
            all(re.fullmatch(pattern, inputs[k]) for k, pattern in patterns.items()), "Invalid approved inputs")
    sub, deployment = inputs["subscription_id"], inputs["deployment"]
    require(sub == sub.lower() and inputs["tenant_id"] == inputs["tenant_id"].lower() and
            inputs["test_group"].lower() != inputs["identity_group"].lower() and
            not inputs["identity_group"].endswith("."), "Invalid identity boundary")
    resources = resource_ids(sub, inputs["test_group"], deployment)
    suffix = resources["namespace"][-20:]
    subject = f"repo:late4dtrain@{inputs['owner_id']}/route66@{inputs['repository_id']}:ref:{inputs['trusted_ref']}"
    group_id = f"/subscriptions/{sub}/resourceGroups/{inputs['identity_group']}"
    identities = {role: f"{group_id}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/"
                        f"r66-{suffix}-{role.replace('_', '-')}" for role in AUDIENCES}
    grants = {}
    for name, (target, role, definition) in ROLES.items():
        assignment = uuid.uuid5(uuid.NAMESPACE_URL, f"route66/{suffix}/{name}")
        grants[name] = dict(id=f"{resources[target]}/providers/Microsoft.Authorization/roleAssignments/{assignment}",
                            scope=resources[target], role=role, definition=definition)
    return dict(inputs=inputs, resources=resources, identities=identities, grants=grants, subject=subject,
                issuer="https://token.actions.githubusercontent.com", audience="api://AzureADTokenExchange")


class Operator(Scope):
    """Reuse only the HTTPS transport and resource checks. Authenticate independently as an Azure CLI user."""

    def __init__(self, inputs):
        require(not any(k in os.environ for k in ("GITHUB_ACTIONS", "ACTIONS_ID_TOKEN_REQUEST_URL",
                                                   "ARM_CLIENT_ID", "ARM_USE_OIDC", "ARM_USE_MSI")),
                "Interactive administrator required")
        self.policy = approval(inputs)
        self.subscription = inputs["subscription_id"]
        self.tenant = inputs["tenant_id"]
        self.group_id = f"/subscriptions/{self.subscription}/resourceGroups/{inputs['test_group']}"
        self.region = inputs["location"]
        self.tokens = {}
        account = setting("AZURE_BOOTSTRAP_ACCOUNT", "[a-z0-9]{3,24}")
        container = r"[a-z0-9][a-z0-9-]{1,61}[a-z0-9]"
        self.shared = setting("AZURE_BOOTSTRAP_CONTAINER", container)
        self.private = setting("BOOTSTRAP_STATE_CONTAINER", container)
        require(self.shared != self.private and not self.policy["resources"]["storage"].endswith("/" + account),
                "Separate state and attestation containers required")
        self.policy["backend"] = dict(account=account, state=self.private, attestation=self.shared)
        self.host = account + ".blob.core.windows.net"
        login = json.loads(capture("az", "account", "show", "--output", "json"))
        require(login["environmentName"] == "AzureCloud" and login["id"].lower() == self.subscription and
                login["tenantId"].lower() == self.tenant and login["user"]["type"] == "user",
                "Unexpected operator account")

    def blob(self, key, value=None, etag=None, *, public=False):
        container = self.shared if public else self.private
        url = f"/{container}/route66/{self.subscription}/{key}"
        if value is None:
            data, version = self.request(self.host, url, missing=True)
            return (json.loads(data) if data else None), version
        condition = {"If-Match": etag} if etag else {"If-None-Match": "*"}
        self.request(self.host, url, json.dumps(value).encode(),
                     {"x-ms-blob-type": "BlockBlob", "Content-Type": "application/json", **condition})

    def output(self):
        return json.loads(capture("terraform", "output", "-json", "attestation", cwd=ROOT))

    def assignments(self, principal):
        # A principal filter includes inherited and child scopes. Even the bus
        # identity has only two allowed grants, so reject any truncated result.
        query = quote(f"principalId eq '{principal}'", safe="")
        path = (f"/subscriptions/{self.subscription}/providers/Microsoft.Authorization/roleAssignments"
                f"?api-version={ROLE_API}&$filter={query}")
        data, _ = self.request(ARM, path)
        result = json.loads(data)
        require(isinstance(result, dict) and isinstance(result.get("value"), list) and result.get("nextLink") is None,
                "Incomplete role assignment inventory")
        return result["value"]

    def check_targets(self, principal):
        resources = self.policy["resources"]
        inputs = self.policy["inputs"]
        tags = self.management(resources["namespace"], API_VERSIONS["namespace"])["tags"]
        record = dict(resources=resources, deployment=inputs["deployment"], candidate=inputs["candidate"],
                      sql_admin_id=principal,
                      created=int(datetime.fromisoformat(tags["created_at"]).timestamp()),
                      expires=int(datetime.fromisoformat(tags["expires_at"]).timestamp()),
                      sql_setup_ipv4=setting("AZURE_SQL_SETUP_IPV4", r"[0-9.]+"),
                      sql_test_ipv4=setting("AZURE_SQL_TEST_IPV4", r"[0-9.]+"))
        validate_sql(dict(record, tenant_id=self.tenant, sql_admin_login=self.policy["identities"]["sql_setup"].split("/")[-1]))
        require(record["created"] <= utc() < record["expires"] - 1800 and
                self.inventory(record) == resources.keys(), "Stale or unexpected deployment")
        self.verify_services(record)


def observe(operator, phase):
    """Read each deterministic ARM ID, including independent grants, even if the state is empty."""
    policy, roles = operator.policy, {}
    inputs = policy["inputs"]
    absent = phase in ("reserved", "clean")
    for role, rid in policy["identities"].items():
        identity = operator.management(rid, IDENTITY_API, missing=absent)
        if absent:
            require(identity is None, "Identity or child federation remains")
            continue
        expected = dict(project="route66", run=inputs["deployment"], revision=inputs["candidate"])
        props = identity["properties"]
        require(identity["id"].lower() == rid.lower() and expected.items() <= identity["tags"].items() and
                identity["location"].replace(" ", "").lower() == inputs["location"] and
                props["tenantId"].lower() == inputs["tenant_id"], "Unexpected identity")
        roles[role] = dict(name=rid.split("/")[-1], client=props["clientId"].lower(),
                           principal=props["principalId"].lower())
        children = operator.management(rid + "/federatedIdentityCredentials", IDENTITY_API)
        require(not children.get("nextLink") and len(children["value"]) == int(phase == "active"),
                "Unexpected federation inventory")
        for fic in children["value"]:
            trust = fic["properties"]
            require(fic["id"].lower() == (rid + "/federatedIdentityCredentials/github").lower() and
                    trust["issuer"] == policy["issuer"] and trust["subject"] == policy["subject"] and
                    trust["audiences"] == [policy["audience"]], "Federation mismatch")
    for key in ("principal", "client"):
        values = {item[key] for item in roles.values()}
        require(len(values) == len(roles) and all(re.fullmatch(GUID, item) and uuid.UUID(item).int for item in values),
                "Invalid identity metadata")
    for grant in policy["grants"].values():
        item = operator.management(grant["id"], ROLE_API, missing=phase != "active")
        if phase != "active":
            require(item is None, "Grant remains")
            continue
        check_grant(item, grant, roles[grant["role"]]["principal"], inputs["subscription_id"])
    return roles


def check_grant(item, grant, principal, subscription):
    props = item["properties"]
    definition = "/providers/microsoft.authorization/roledefinitions/" + grant["definition"]
    require(item["id"].lower() == grant["id"].lower() and props["scope"].lower() == grant["scope"].lower()
            and props["roleDefinitionId"].lower() in (definition, "/subscriptions/" + subscription + definition)
            and props["principalId"].lower() == principal
            and props["principalType"] == "ServicePrincipal" and not props.get("condition"),
            "Grant differs from approval")


def immutable(operator, key, item, *, public=False):
    previous, etag = operator.blob(key, public=public)
    if etag is None:
        operator.blob(key, item, public=public)
    else:
        require(previous == item, "Conflicting operator history")


def check_assignments(operator, identities, *, active=False):
    """Check for other assignments as well as the exact grant IDs examined by observe()."""
    require(set(identities) == set(AUDIENCES), "Incomplete identity checkpoint")
    principals = {item["principal"] for item in identities.values()}
    require(len(principals) == len(identities) and
            all(re.fullmatch(GUID, p) and p.lower() == p and uuid.UUID(p).int for p in principals),
            "Invalid principal checkpoint")
    for role, identity in identities.items():
        principal = identity["principal"]
        expected = {g["id"].lower(): g for g in operator.policy["grants"].values() if active and g["role"] == role}
        for assignment in operator.assignments(principal):
            rid = assignment["id"].lower()
            require(rid in expected, "Unexpected role assignment for deployment identity")
            check_grant(assignment, expected.pop(rid), principal, operator.subscription)
        require(not expected, "Approved role assignment missing from inventory")


def check_state(policy, state, phase):
    expected = {("azurerm_user_assigned_identity", key): rid for key, rid in policy["identities"].items()}
    if phase == "active":
        for key, rid in policy["identities"].items():
            expected["azurerm_federated_identity_credential", key] = rid + "/federatedIdentityCredentials/github"
        for key, grant in policy["grants"].items():
            expected["azurerm_role_assignment", key] = grant["id"]
    for resource in state["resources"]:
        require(resource["mode"] == "managed" and resource["name"] == "run" and not resource.get("module")
                and resource["type"] in ("azurerm_user_assigned_identity", "azurerm_federated_identity_credential",
                                         "azurerm_role_assignment"), "Unexpected operator state resource")
        for instance in resource["instances"]:
            rid = expected.pop((resource["type"], instance["index_key"]), None)
            require(rid and not instance.get("deposed") and instance.get("status") != "tainted"
                    and instance["attributes"]["id"].lower() == rid.lower(), "Unexpected operator state ID")
    require(not expected, "Incomplete operator state")


def execute(operator, action):
    policy = operator.policy
    inputs = policy["inputs"]
    deployment = inputs["deployment"]
    ref = dict(deployment=deployment, candidate=inputs["candidate"])
    reservation = dict(ref, phase="reserved")
    history = f"records/{deployment}.json"
    intent = f"approvals/{deployment}.json"
    current, etag = operator.blob("active.json", public=True)
    state, version = operator.blob(deployment + ".tfstate")
    if action == "reserve":
        require((etag is None or current.get("phase") == "clean" and current.get("verified_absent") is True
                 or current == reservation) and version is None and operator.blob(history, public=True)[1] is None,
                "Deployment already used or awaiting recovery")
        observe(operator, "reserved")
        immutable(operator, intent, policy)
        operator.blob("active.json", reservation, etag, public=True)
        return
    require(etag and all(current.get(k) == v for k, v in ref.items()) and operator.blob(intent)[0] == policy,
            "Use the original approval and deployment")
    prior, prior_etag = operator.blob(f"prepared/{deployment}.json")
    if prior_etag is None:
        require(current == reservation, "Missing identity checkpoint")
    else:
        require(prior and state and state["lineage"] == prior["lineage"], "Bootstrap state lineage changed")
    if action == "clean":
        require((state is not None and state["version"] == 4 and not state["resources"] and not state["outputs"])
                or (version is None and current == reservation), "Recover bootstrap Terraform state first")
        observe(operator, "clean")
        if prior:
            # The identities no longer exist. Use the original private object IDs
            # to detect any orphan grants before publishing verified absence.
            check_assignments(operator, prior["identities"])
        clean = dict(ref, phase="clean", identities={}, grants={}, verified_absent=True)
        immutable(operator, history, clean, public=True)
        operator.blob("active.json", clean, etag, public=True)
        return

    require(action in ("prepared", "authorize", "active") and state and state["version"] == 4 and state["lineage"],
            "Missing bootstrap state")
    phase = "active" if action == "active" else "prepared"
    check_state(policy, state, phase)
    roles = observe(operator, phase)
    item = operator.output()
    expected = dict(ref, phase=phase, subscription=inputs["subscription_id"], tenant=inputs["tenant_id"],
                    subject=policy["subject"], identities=roles, grants={})
    if phase == "active":
        expected["grants"] = {name: grant["id"].lower() for name, grant in policy["grants"].items()}
    require(item == state["outputs"]["attestation"]["value"], "Wrong Terraform backend or output")
    normalized = dict(item, grants={name: rid.lower() for name, rid in item["grants"].items()})
    require(normalized == expected, "Attestation does not match ARM")
    checkpoint = dict(lineage=state["lineage"], identities=roles)
    if action == "prepared":
        require(current == reservation or current == item, "Unexpected phase")
        immutable(operator, f"prepared/{deployment}.json", checkpoint)
        check_assignments(operator, roles)
    else:
        require(prior == checkpoint and (current == dict(item, phase="prepared", grants={})
                                         or action == "active" and current == item), "Identity rotation or stale approval")
        operator.check_targets(roles["sql_setup"]["principal"])
        check_assignments(operator, roles, active=action == "active")
        if action == "authorize":
            immutable(operator, f"authorized/{deployment}.json", checkpoint)
            return
        require(operator.blob(f"authorized/{deployment}.json")[0] == checkpoint, "No prior grant approval")
    operator.blob("active.json", item, etag, public=True)


if __name__ == "__main__":
    try:
        action, filename = sys.argv[1:]
        execute(Operator(json.loads(Path(filename).read_text(encoding="utf-8"))), action)
        print("Operator record verified.")
    except Exception:
        sys.exit("Operator check failed. Preserve state and inspect the original deployment privately.")
