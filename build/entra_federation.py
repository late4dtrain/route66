"""Prepare one explicit Entra application trust offline or audit a dedicated app read-only."""

import argparse
import json
import os
import re
import subprocess
import sys
import uuid
from pathlib import Path

from azure_access import EXCHANGE, ISSUER
from state_access import private_path, unique_fields
from azure_scope import GUID, OWNER_ID, REPOSITORY, REPOSITORY_ID, capture, is_route66_repository, require


MAIN = "refs/heads/main"
RELEASE = "environment:azure-release"
AUDITS = ("audit-empty", "audit-before-grants", "audit-trust")


def guid(value):
    require(isinstance(value, str) and re.fullmatch(GUID, value) and str(uuid.UUID(value)) == value and uuid.UUID(value).int,
            "Expected a canonical nonzero ID")
    return value


def expected(settings):
    owner, repo = (settings[key] for key in ("owner_id", "repository_id"))
    require(owner == str(OWNER_ID) and repo == str(REPOSITORY_ID), "Unexpected immutable IDs")
    ref = settings["trusted_ref"]
    require(ref in (MAIN, RELEASE), "Expected immutable main or the protected release environment")
    purpose, name, context = (("main", "route66-main", "ref:" + MAIN) if ref == MAIN
                              else ("release", "route66-azure-release", RELEASE))
    main = [guid(settings["main_" + field]) for field in ("client_id", "principal_id")]
    ids = main
    if purpose == "release" or settings.get("release_client_id") or settings.get("release_principal_id"):
        ids = main + [guid(settings.get("release_" + field)) for field in ("client_id", "principal_id")]
    require(len(set(ids)) == len(ids), "Dedicated main and release identities are required")
    require(guid(settings["subscription_id"]) != guid(settings["tenant_id"]), "Duplicate subscription and tenant")
    trust = dict(name=name, issuer=ISSUER, audiences=[EXCHANGE],
                 subject=f"repo:late4dtrain@{owner}/route66@{repo}:{context}")
    return purpose, trust


def write_new(path, trust):
    path = private_path(path)
    require(path.suffix == ".json", "Use a private external JSON file")
    with os.fdopen(os.open(path, os.O_CREAT | os.O_WRONLY | os.O_EXCL, 0o600), "w", encoding="utf8") as output:
        json.dump(trust, output, indent=2)
        output.write("\n")


def read(*args):
    return json.loads(capture(*args))


def audit(settings, *, action):
    require(action in AUDITS, "Unknown audit mode")
    require(not any(key in os.environ for key in ("GITHUB_ACTIONS", "ACTIONS_ID_TOKEN_REQUEST_URL",
                                                 "ARM_CLIENT_ID", "ARM_USE_OIDC")), "Independent operator required")
    purpose, trust = expected(settings)
    client, principal = (settings[purpose + "_" + field] for field in ("client_id", "principal_id"))
    repository = read("gh", "api", "--hostname", "github.com", "--method", "GET", f"repos/{REPOSITORY}")
    require(is_route66_repository(repository), "Wrong repository")
    account = read("az", "account", "show", "-o", "json")
    require(account["environmentName"] == "AzureCloud" and account["user"]["type"] == "user"
            and account["tenantId"].lower() == settings["tenant_id"]
            and account["id"].lower() == settings["subscription_id"], "Wrong account")
    app = read("az", "ad", "app", "show", "--id", client, "-o", "json")
    sp = read("az", "ad", "sp", "show", "--id", client, "-o", "json")
    name = "route66-github-azure-" + ("ci" if purpose == "main" else "release")
    require(app["appId"] == sp["appId"] == client and app["displayName"] == sp["displayName"] == name
            and sp["id"] == principal and sp["appOwnerOrganizationId"] == settings["tenant_id"]
            and sp["accountEnabled"] is True and sp["servicePrincipalType"] == "Application"
            and app["signInAudience"] == "AzureADMyOrg", "Unexpected app or service principal")
    for obj in (app, sp):
        require(obj["keyCredentials"] == [] and obj["passwordCredentials"] == [], "Remove alternate credentials")
    require(app["requiredResourceAccess"] == [] and all(
        app[platform]["redirectUris"] == [] for platform in ("web", "spa", "publicClient")),
        "Unexpected API permission requests or redirects")
    for relationship in ("transitiveMemberOf", "appRoleAssignments", "oauth2PermissionGrants"):
        result = read("az", "rest", "--method", "get", "--url",
                      f"https://graph.microsoft.com/v1.0/servicePrincipals/{principal}/{relationship}", "-o", "json")
        require(result["value"] == [] and "@odata.nextLink" not in result, "Unexpected inherited or API access")
    if action != "audit-trust":
        # Pin the subscription explicitly. Include descendants as well as inherited assignments.
        roles = read("az", "role", "assignment", "list", "--subscription", settings["subscription_id"],
                     "--assignee-object-id", principal, "--all", "--include-inherited",
                     "--fill-principal-name", "false", "--fill-role-definition-name", "false", "-o", "json")
        require(roles == [], "Expected zero visible role assignments in the selected subscription")
    credentials = read("az", "ad", "app", "federated-credential", "list", "--id", guid(app["id"]), "-o", "json")
    if action != "audit-empty":
        credential, = credentials
        require(all(credential[k] == v for k, v in trust.items()) and not credential.get("claimsMatchingExpression"),
                "Trust differs from the approved explicit subject")
    else:
        require(credentials == [], "Existing federation requires independent review")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", *AUDITS))
    parser.add_argument("inputs", type=Path, help="Private access root tfvars JSON")
    parser.add_argument("--output", type=Path, help="New absolute JSON path outside the repository for prepare")
    args = parser.parse_args(argv)
    try:
        settings = json.loads(private_path(args.inputs).read_bytes(), object_pairs_hook=unique_fields)
        if args.action == "prepare":
            require(args.output is not None, "An output path is required")
            write_new(args.output, expected(settings)[1])
            print("Prepared an explicit credential for private review. No account changes.")
        else:
            require(args.output is None, "Audit is read-only")
            audit(settings, action=args.action)
            print("Verified repository and application identity and expected federation state.")
            if args.action == "audit-trust":
                print("This trust check does not inspect Azure RBAC.")
            else:
                print("No visible role assignments in the selected subscription, including child and inherited scopes.")
    except (OSError, ValueError, AttributeError, KeyError, TypeError, subprocess.SubprocessError):
        print("Federation check failed. Review operator permissions, identity and private inputs.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
