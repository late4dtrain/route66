"""Read-only checks for the administrator-managed Route66 identity baseline."""

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import uuid
from pathlib import Path
from urllib.parse import quote

from azure_scope import ARM, GUID, OWNER_ID, REPOSITORY, REPOSITORY_ID, Scope, capture, require
from live_identity import AUDIENCES


IDENTITY_API = "2023-01-31"
ROLE_API = "2022-04-01"
SUBJECT = f"repo:late4dtrain@{OWNER_ID}/route66@{REPOSITORY_ID}:"
SUBJECTS = {"github-main": SUBJECT + "ref:refs/heads/main",
            "github-release": SUBJECT + "environment:azure-release"}
TABLE = "Microsoft.Storage/storageAccounts/tableServices/tables"
BUS = "Microsoft.ServiceBus/namespaces"
TOPOLOGY = ("queues", "topics", "topics/subscriptions", "topics/subscriptions/rules")
PERMISSIONS = {
    "bus": dict(actions=[], dataActions=[
        "Microsoft.ServiceBus/namespaces/messages/send/action",
        "Microsoft.ServiceBus/namespaces/messages/receive/action"], notDataActions=[]),
    "bus_admin": dict(actions=[BUS + "/read"] + [
        f"{BUS}/{entity}/{verb}" for entity in TOPOLOGY for verb in ("read", "write")
    ], dataActions=["Microsoft.ServiceBus/*"], notDataActions=[
        "Microsoft.ServiceBus/namespaces/generateUserDelegationKey/action",
        "Microsoft.ServiceBus/namespaces/revokeUserDelegationKeys/action"]),
    "tables": dict(actions=[TABLE + "/" + verb for verb in ("read", "write", "delete")],
                   dataActions=[TABLE + "/entities/" + verb for verb in
                                ("read", "write", "delete", "add/action", "update/action")], notDataActions=[]),
}


def canonical_id(value):
    return isinstance(value, str) and re.fullmatch(GUID, value) and value == value.lower() and uuid.UUID(value).int


def identity_name(subscription, role):
    require(role in AUDIENCES and canonical_id(subscription), "Unexpected subscription or role")
    suffix = hashlib.sha256(f"{REPOSITORY}:{subscription}:live".encode()).hexdigest()[:20]
    return f"r66-{suffix}-{role.replace('_', '-')}"


def check_inventory(subscription, identities):
    require(isinstance(identities, dict) and identities.keys() == AUDIENCES.keys(), "Incomplete identity inventory")
    identifiers = set()
    for role, item in identities.items():
        require(isinstance(item, dict) and set(item) == {"name", "principal", "client"}
                and item["name"] == identity_name(subscription, role),
                "Unexpected identity name or fields")
        for key in ("principal", "client"):
            value = item[key]
            require(canonical_id(value) and value not in identifiers, "Invalid or duplicate principal or client")
            identifiers.add(value)


def role_id(scope, role, principal=None):
    name = f"route66/live/{scope.group_id.lower()}/{role}"
    return str(uuid.uuid5(uuid.NAMESPACE_URL, name + ("/" + principal if principal else "")))


def check_definition(scope, role, definition):
    suffix = "/providers/microsoft.authorization/roledefinitions/" + role_id(scope, role)
    expected = {prefix + suffix for prefix in
                (scope.group_id.lower(), "/subscriptions/" + scope.subscription)}
    require(definition.lower() in expected, "Unrecognised role definition")
    path = scope.group_id + "/providers/Microsoft.Authorization/roleDefinitions/" + role_id(scope, role)
    data, _ = scope.request(ARM, path + "?api-version=" + ROLE_API)
    item = json.loads(data)
    props = item["properties"]
    require(item["id"].lower() in expected and props["type"] == "CustomRole"
            and [v.lower() for v in props["assignableScopes"]] == [scope.group_id.lower()]
            and len(props["permissions"]) == 1, "Unexpected role scope or type")
    rights = props["permissions"][0]
    for field, values in dict(PERMISSIONS[role], notActions=[]).items():
        actual = rights.get(field, [])
        require(isinstance(actual, list) and sorted(actual) == sorted(values), "Unexpected role permissions")
    require(not rights.get("condition") and not rights.get("conditionVersion"), "Unexpected condition")


def verify_assignments(scope, identities, *, subscription_wide=False):
    """Verify all three principals. The administrator additionally checks outside the test group."""
    check_inventory(scope.subscription, identities)
    root = "/subscriptions/" + scope.subscription if subscription_wide else scope.group_id
    for role, identity in identities.items():
        principal = identity["principal"]
        query = quote(f"principalId eq '{principal}'", safe="")
        path = (root + "/providers/Microsoft.Authorization/roleAssignments"
                f"?api-version={ROLE_API}&$filter={query}")
        data, _ = scope.request(ARM, path)
        result = json.loads(data)
        expected = int(role in PERMISSIONS)
        require(isinstance(result["value"], list) and len(result["value"]) == expected
                and result.get("nextLink") is None, "Incorrect or incomplete assignment inventory")
        if expected:
            assignment, = result["value"]
            rid = scope.group_id + "/providers/Microsoft.Authorization/roleAssignments/" + role_id(scope, role, principal)
            props = assignment["properties"]
            require(assignment["id"].lower() == rid.lower() and props["scope"].lower() == scope.group_id.lower()
                    and props["principalId"].lower() == principal and props["principalType"] == "ServicePrincipal"
                    and not props.get("condition") and not props.get("conditionVersion"), "Unexpected assignment")
            check_definition(scope, role, props["roleDefinitionId"])


class Operator(Scope):
    """Use an independent CLI user's read-only session and an approved local checkout."""

    def __init__(self, inputs):
        require(not any(k in os.environ for k in ("GITHUB_ACTIONS", "ACTIONS_ID_TOKEN_REQUEST_URL",
                                                   "ARM_CLIENT_ID", "ARM_USE_OIDC", "ARM_USE_MSI")),
                "Independent operator required")
        groups = {"test_group", "identity_group", "ci_state_group"}
        require(set(inputs) == groups | {"subscription_id", "tenant_id", "location", "approved_subjects", "identities"},
                "Unexpected baseline inputs")
        require(all(re.fullmatch(r"[-a-zA-Z0-9_().]{1,90}", inputs[k]) and not inputs[k].endswith(".") for k in groups)
                and len({inputs[k].lower() for k in groups}) == len(groups), "Invalid resource group boundary")
        self.subscription = inputs["subscription_id"]
        self.tenant = inputs["tenant_id"]
        self.region = inputs["location"]
        self.tokens = {}
        self.identities = inputs["identities"]
        check_inventory(self.subscription, self.identities)
        require(all(canonical_id(value) for value in (self.subscription, self.tenant))
                and self.subscription != self.tenant and re.fullmatch("[a-z][a-z0-9]{1,30}", self.region),
                "Invalid operator scope")
        group = f"/subscriptions/{self.subscription}/resourceGroups/"
        self.group_id = group + inputs["test_group"]
        self.identity_group = group + inputs["identity_group"]
        approved = inputs["approved_subjects"]
        require(isinstance(approved, list) and len(set(approved)) == len(approved) and
                SUBJECTS["github-main"] in approved and set(approved) <= set(SUBJECTS.values()),
                "Approve only the immutable main and optional release environment subjects")
        self.subjects = {name: subject for name, subject in SUBJECTS.items() if subject in approved}
        login = json.loads(capture("az", "account", "show", "--output", "json"))
        require(login["environmentName"] == "AzureCloud" and login["id"].lower() == self.subscription and
                login["tenantId"].lower() == self.tenant and login["user"]["type"] == "user",
                "Unexpected operator account")

    def audit(self):
        resources = self.management(self.group_id + "/resources", "2021-04-01")
        require(resources["value"] == [] and not resources.get("nextLink"), "Expected an empty test group")
        identities = self.identities
        check_inventory(self.subscription, identities)
        for role, item in identities.items():
            rid = self.identity_group + "/providers/Microsoft.ManagedIdentity/userAssignedIdentities/" + item["name"]
            identity = self.management(rid, IDENTITY_API)
            props = identity["properties"]
            tags = dict(project="route66", purpose="live-tests", role=role)
            require(identity["id"].lower() == rid.lower() and tags.items() <= identity["tags"].items()
                    and identity["location"].replace(" ", "").lower() == self.region
                    and props["tenantId"].lower() == self.tenant
                    and props["clientId"].lower() == item["client"] and props["principalId"].lower() == item["principal"],
                    "Approved identity does not match Azure")
            # principalId filtering in ARM cannot establish group-derived or Graph access.
            # These independent checks require the administrator's directory visibility.
            for relation in ("transitiveMemberOf", "appRoleAssignments", "oauth2PermissionGrants"):
                url = "https://graph.microsoft.com/v1.0/servicePrincipals/" + item["principal"] + "/" + relation
                response = json.loads(capture("az", "rest", "--method", "get", "--url", url, "--output", "json"))
                require(response["value"] == [] and "@odata.nextLink" not in response, "Unexpected directory access")
            children = rid + "/federatedIdentityCredentials"
            credentials = self.management(children, IDENTITY_API)
            expected = {f"{children}/{name}".lower(): sub for name, sub in self.subjects.items()}
            require(not credentials.get("nextLink") and len(credentials["value"]) == len(expected),
                    "Incorrect federation count")
            for credential in credentials["value"]:
                trust = credential["properties"]
                subject = expected.pop(credential["id"].lower(), None)
                require(subject and trust["issuer"] == "https://token.actions.githubusercontent.com"
                        and trust["subject"] == subject and trust["audiences"] == ["api://AzureADTokenExchange"]
                        and not trust.get("claimsMatchingExpression"), "Unexpected trust")
        verify_assignments(self, identities, subscription_wide=True)
        return identities


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("action", choices=["audit"])
    parser.add_argument("inputs", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        from state_access import private_path, unique_fields

        output = private_path(args.output)
        require(output.suffix == ".json" and not output.exists(), "Use a new private JSON path")
        inputs = json.loads(private_path(args.inputs).read_bytes(), object_pairs_hook=unique_fields)
        identities = Operator(inputs).audit()
        with os.fdopen(os.open(output, os.O_CREAT | os.O_WRONLY | os.O_EXCL, 0o600), "w", encoding="utf8") as file:
            json.dump(identities, file, separators=(",", ":"), sort_keys=True)
        print("Identity baseline verified. Keep the three-identity inventory private.")
        return 0
    except (OSError, ValueError, LookupError, AttributeError, TypeError, subprocess.SubprocessError):
        print("Baseline verification failed. Review the approved identities and Azure access privately.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
