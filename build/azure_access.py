"""Trusted Azure setup. Verify the fixed baseline without role or identity administration."""

import http.client
import json
import os
import sys
from contextlib import closing
from urllib.parse import parse_qsl, urlencode, urlsplit

from azure_scope import (DEPLOYMENT, NUMBER, OWNER_ID, REPOSITORY, REPOSITORY_ID, SHA,
                         Scope, release_label, require, require_route66_job, setting, utc)
from bootstrap_controller import check_inventory, verify_assignments
from live_identity import AUDIENCES, CANDIDATE, GrantRejected, claims, targets, token_response, validate_grant

ISSUER = "https://token.actions.githubusercontent.com"
EXCHANGE = "api://AzureADTokenExchange"
REPO_SUBJECT = f"repo:late4dtrain@{OWNER_ID}/route66@{REPOSITORY_ID}"
RELEASE_ENVIRONMENT = "azure-release"
MAX_LIFETIME = 7200
CLOCK_MARGIN = 300


def subject():
    require_route66_job()
    label = release_label()
    if label == "manual":
        return REPO_SUBJECT + ":ref:refs/heads/main"
    return REPO_SUBJECT + ":environment:" + RELEASE_ENVIRONMENT


def fetch(host, path, headers=None, body=None):
    # Never follow redirects with assertions, access tokens or runner credentials.
    with closing(http.client.HTTPSConnection(host, timeout=15)) as connection:
        connection.request("POST" if body else "GET", path, body=body, headers=headers or {})
        response = connection.getresponse()
        require(response.status == 200, "Request denied")
        data = response.read(32769)
        require(len(data) <= 32768, "Response too large")
        return data


def assertion():
    expected_subject = subject()
    ref = os.environ["GITHUB_REF"]
    event = os.environ["GITHUB_EVENT_NAME"]
    workflow = os.environ["GITHUB_WORKFLOW_REF"]
    callers = {"push": ("release",), "schedule": ("terraform-azure-destroy",),
               "workflow_dispatch": ("integration-tests", "terraform-azure-destroy")}[event]
    sha = setting("GITHUB_SHA", SHA)
    candidate = setting("CANDIDATE_SHA", SHA)
    workflow_sha = setting("GITHUB_WORKFLOW_SHA", SHA)
    # GitHub can report the tag object SHA as well as its peeled, checked-out commit.
    require(os.environ["RUNNER_ENVIRONMENT"] == "github-hosted" and os.environ["GITHUB_REF_PROTECTED"] == "true"
            and workflow in {f"{REPOSITORY}/.github/workflows/{name}.yml@{ref}" for name in callers}
            and workflow_sha in (sha, candidate) and (event == "push" or candidate == sha),
            "Unexpected runner or caller")
    url = urlsplit(os.environ["ACTIONS_ID_TOKEN_REQUEST_URL"])
    require(url.scheme == "https" and url.hostname and url.hostname.endswith(".actions.githubusercontent.com")
            and url.port in (None, 443) and url.username is None and not url.fragment
            and all(key.lower() != "audience" for key, _ in parse_qsl(url.query, keep_blank_values=True)),
            "Unexpected OIDC issuer endpoint")
    path = url.path + "?" + "&".join(filter(None, (url.query, urlencode({"audience": EXCHANGE}))))
    header = {"Authorization": "Bearer " + os.environ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]}
    token = json.loads(fetch(url.hostname, path, header))["value"]
    expected = dict(iss=ISSUER, aud=EXCHANGE, sub=expected_subject, repository=REPOSITORY,
                    repository_id=str(REPOSITORY_ID), repository_owner_id=str(OWNER_ID), ref=ref,
                    ref_type="tag" if event == "push" else "branch", event_name=event,
                    workflow_ref=workflow, workflow_sha=workflow_sha, runner_environment="github-hosted",
                    run_id=setting("GITHUB_RUN_ID", NUMBER), run_attempt=setting("GITHUB_RUN_ATTEMPT", NUMBER))
    actual = claims(token)
    if event == "push":
        expected["environment"] = RELEASE_ENVIRONMENT
    else:
        require("environment" not in actual, "Unexpected environment")
    job = f"{REPOSITORY}/.github/workflows/azure-terraform.yml@"
    require(actual.get("sha") in (sha, candidate) and actual.get("job_workflow_sha") in (sha, candidate)
            and actual.get("job_workflow_ref") in {job + ref, job + sha, job + candidate},
            "Unexpected reusable workflow")
    now = utc()
    require(all(actual.get(k) == v for k, v in expected.items())
            and all(type(actual.get(k)) is int for k in ("iat", "nbf", "exp"))
            and 0 < actual["nbf"] <= actual["iat"] <= now + CLOCK_MARGIN
            and actual["iat"] < actual["exp"] <= actual["iat"] + 900 and now < actual["exp"],
            "Unexpected GitHub assertion")
    return token


def exchange(role, tenant, identity):
    body = urlencode(dict(client_id=identity["client"], grant_type="client_credentials",
                          scope=AUDIENCES[role] + "/.default", client_assertion=assertion(),
                          client_assertion_type="urn:ietf:params:oauth:client-assertion-type:jwt-bearer")).encode()
    requested = utc()
    try:
        result = json.loads(fetch("login.microsoftonline.com", f"/{tenant}/oauth2/v2.0/token",
                                  {"Content-Type": "application/x-www-form-urlencoded"}, body),
                            object_pairs_hook=unique_fields)
    except Exception:
        print(f"::error::Entra exchange failed for {role}.", flush=True)
        raise
    try:
        return token_response(role, tenant, identity, result, requested)
    except GrantRejected as reason:
        print(f"::error::Rejected {role} response: {reason}.", flush=True)
        raise
    except Exception:
        print(f"::error::Rejected {role} response during identity or binding validation.", flush=True)
        raise


def unique_fields(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "Duplicate identity fields")
    return obj


def identities_for(scope):
    identities = json.loads(os.environ["ROUTE66_AZURE_IDENTITIES"], object_pairs_hook=unique_fields)
    require(isinstance(identities, dict) and all(isinstance(item, dict) and
            all(isinstance(v, str) for v in item.values()) for item in identities.values()),
            "Malformed identity inventory")
    check_inventory(scope.subscription, identities)
    reserved = {scope.client, scope.tenant, scope.subscription}
    require(all(value == value.lower() and value not in reserved for item in identities.values()
                for value in (item["client"], item["principal"])), "Invalid or reused identity")
    return identities


def verified_identities(scope, record=None):
    identities = identities_for(scope)
    verify_assignments(scope, identities)
    return identities


def check_exchanges(scope):
    """Only on the empty, protected-main recovery check. No credential leaves this process."""
    identities = verified_identities(scope)
    failed = False
    for role in sorted(CANDIDATE):
        try:
            exchange(role, scope.tenant, identities[role])
        except Exception:
            failed = True
            print(f"::error::Exchange check failed for {role}.", flush=True)
        else:
            print(f"Verified {role} exchange and discarded the grant.", flush=True)
    require(not failed, "One or more exchanges failed")


def prepare_settings(scope, deployment):
    expected = "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)
    require(deployment == expected == setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT), "Wrong deployment")
    verified_identities(scope)


def check_target(scope, record):
    expected = "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)
    require(record["deployment"] == expected == setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT)
            and record["candidate"] == setting("CANDIDATE_SHA", SHA) and record["release"] == release_label()
            and record["resources"] == scope.targets(expected, record["release"]), "Setup target changed")


def before_apply(record):
    scope = Scope()
    check_target(scope, record)
    verified_identities(scope, record)


def verify_clean(record):
    # No per-run role writes. Verify that the expected baseline still matches
    # after deletion.
    verified_identities(Scope(), record)


def issuance_budget(record):
    # The persisted reservation must cover even a request that succeeds after the client times out.
    require(record["phase"] == "ready" and type(record["reuse_after"]) is int
            and type(record["expires"]) is int, "Missing token reservation")
    remaining = min(record["reuse_after"] - MAX_LIFETIME - CLOCK_MARGIN, record["expires"] - 1800,
                    int(setting("TERRAFORM_DEADLINE", NUMBER))) - utc()
    require(remaining > 30, "Insufficient issuance window")
    return remaining


def issue(record, role, tenant, identities):
    issuance_budget(record)
    identity = identities[role]
    grant = exchange(role, tenant, identity)
    require(grant["client"] == identity["client"] and grant["principal"] == identity["principal"]
            and grant["expires"] + CLOCK_MARGIN <= record["reuse_after"], "Grant exceeds its reservation")
    return grant


def authorize(record, endpoints):
    from azure_handoff import encrypt
    scope = Scope()
    check_target(scope, record)
    deployment = record["deployment"]
    expected = targets(scope.subscription, deployment, record["release"])
    ids = {key: record["resources"][role] for key, role in
           (("servicebus_namespace_id", "namespace"), ("storage_account_id", "storage"), ("aci_id", "aci"))}
    require(set(endpoints) == set(expected) | set(ids) and
            all(endpoints[k] == v for k, v in expected.items()) and
            all(endpoints[k].lower() == v.lower() for k, v in ids.items()), "Unexpected Terraform output")
    identities = verified_identities(scope, record)
    grants = {}
    for role in sorted(CANDIDATE):
        try:
            grants[role] = issue(record, role, scope.tenant, identities)
        except Exception:
            print(f"::error::Could not issue a reserved {role} grant.", flush=True)
            raise
    require(verified_identities(scope, record) == identities, "Identity baseline changed during verification")
    issuance_budget(record)
    for role, grant in grants.items():
        validate_grant(role, scope.tenant, grant, minimum=900)
    try:
        encrypt(record, dict(version=3, deployment=deployment, subscription=scope.subscription,
                             tenant=scope.tenant, targets=expected, grants=grants))
    except Exception:
        print("::error::Could not bind and encrypt the verified grant envelope.", flush=True)
        raise


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        require(operation == "issuer", "Unknown operation")
        assertion()
    except Exception:
        sys.exit("::error::Azure workload identity verification failed")
