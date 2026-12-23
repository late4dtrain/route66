"""Trusted Azure setup. Verify the fixed baseline without role or identity administration."""

import http.client
import json
import os
import sys
from contextlib import closing
from pathlib import Path
from urllib.parse import parse_qsl, urlencode, urlsplit

from azure_plan import public_address
from azure_scope import (DEPLOYMENT, NUMBER, OWNER_ID, REPOSITORY, REPOSITORY_ID, SHA,
                         Scope, capture, release_label, require, require_route66_job, setting, utc)
from bootstrap_controller import check_inventory, verify_assignments
from live_identity import AUDIENCES, CANDIDATE, claims, environment, targets, validate_grant
from local_services import clean_env

ISSUER = "https://token.actions.githubusercontent.com"
EXCHANGE = "api://AzureADTokenExchange"
REPO_SUBJECT = f"repo:late4dtrain@{OWNER_ID}/route66@{REPOSITORY_ID}"
RELEASE_ENVIRONMENT = "azure-release"
MAX_LIFETIME = 7200
CLOCK_MARGIN = 300
SQL_PROBE = Path(__file__).resolve().parent / "live-sql-probe/bin/Release/net10.0/LiveSqlProbe.dll"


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


def observe_egress():
    observations = []
    for host in ("api.ipify.org", "checkip.amazonaws.com"):
        observations.append(public_address(fetch(host, "/").decode("ascii").rstrip("\r\n")))
    require(observations[0] == observations[1], "Egress observations disagree")
    return observations[0]


def check_egress(name):
    require(public_address(os.environ[name]) == observe_egress(), "Runner source address changed")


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
    result = json.loads(fetch("login.microsoftonline.com", f"/{tenant}/oauth2/v2.0/token",
                              {"Content-Type": "application/x-www-form-urlencoded"}, body))
    token = result["access_token"]
    issued = claims(token)
    require(result.get("token_type") == "Bearer" and type(issued.get("nbf")) is int,
            "Unexpected token response")
    grant = dict(token=token, principal=identity["principal"], client=identity["client"],
                 expires=issued["exp"])
    validate_grant(role, tenant, grant, minimum=900)
    return grant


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
    if record is not None:
        admin = identities["sql_setup"]
        require(admin["principal"] == record["sql_admin_id"] and admin["name"] == record["sql_admin_login"],
                "Unexpected SQL administrator")
    verify_assignments(scope, identities)
    return identities


def prepare_settings(scope, deployment):
    from azure_handoff import test_ipv4
    expected = "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)
    require(deployment == expected == setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT), "Wrong deployment")
    setup = public_address(observe_egress())
    test = public_address(test_ipv4())
    require(test != setup, "Setup and tests must have distinct public addresses")
    admin = verified_identities(scope)["sql_setup"]
    os.environ.update(AZURE_SQL_SETUP_IPV4=setup, AZURE_SQL_TEST_IPV4=test,
                      AZURE_SQL_ADMIN_ID=admin["principal"], AZURE_SQL_ADMIN_LOGIN=admin["name"])


def check_target(scope, record):
    expected = "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)
    require(record["deployment"] == expected == setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT)
            and record["candidate"] == setting("CANDIDATE_SHA", SHA) and record["release"] == release_label()
            and record["resources"] == scope.targets(expected, record["release"])
            and record["sql_setup_ipv4"] == public_address(os.environ["AZURE_SQL_SETUP_IPV4"])
            and record["sql_test_ipv4"] == public_address(os.environ["AZURE_SQL_TEST_IPV4"])
            and record["sql_setup_ipv4"] != record["sql_test_ipv4"], "Setup target changed")
    check_egress("AZURE_SQL_SETUP_IPV4")


def before_apply(record):
    scope = Scope()
    check_target(scope, record)
    verified_identities(scope, record)


def verify_clean(record):
    # No per-run role writes. Verify that the expected baseline still matches
    # after deletion. Never make cleanup depend on a new SQL route.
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


def probe_sql(tenant, identities, endpoints, *, record):
    # Only this trusted, separately compiled tool can receive the setup identity.
    for operation in ("setup", "runtime", "schema"):
        role = "sql_" + operation
        grant = issue(record, role, tenant, identities)
        env = clean_env() | environment(role, tenant, endpoints, grant)
        env["ROUTE66_LIVE_SQL_EXPECTED_IPV4"] = record["sql_setup_ipv4"]
        if operation == "setup":
            env.update(ROUTE66_LIVE_SQL_RUNTIME_CLIENT_ID=identities["sql_runtime"]["client"],
                       ROUTE66_LIVE_SQL_SCHEMA_CLIENT_ID=identities["sql_schema"]["client"])
        capture("dotnet", str(SQL_PROBE), operation, cwd=SQL_PROBE.parent,
                env=env, timeout=min(195, issuance_budget(record)))


def authorize(record, endpoints):
    from azure_handoff import encrypt
    scope = Scope()
    check_target(scope, record)
    deployment = record["deployment"]
    expected = targets(scope.subscription, deployment, record["release"])
    ids = {key: record["resources"][role] for key, role in
           (("servicebus_namespace_id", "namespace"), ("storage_account_id", "storage"),
            ("sql_server_id", "sql_server"), ("sql_database_id", "sql_database"))}
    require(set(endpoints) == set(expected) | set(ids) and
            all(endpoints[k] == v for k, v in expected.items()) and
            all(endpoints[k].lower() == v.lower() for k, v in ids.items()), "Unexpected Terraform output")
    identities = verified_identities(scope, record)
    # The SQL probe retries transient provisioning errors only. Never retry a permission,
    # target or assertion failure by issuing a fresh set of credentials.
    probe_sql(scope.tenant, identities, expected, record=record)
    grants = {role: issue(record, role, scope.tenant, identities) for role in sorted(CANDIDATE)}
    require(verified_identities(scope, record) == identities, "Identity baseline changed during verification")
    check_egress("AZURE_SQL_SETUP_IPV4")
    issuance_budget(record)
    for role, grant in grants.items():
        validate_grant(role, scope.tenant, grant, minimum=900)
    encrypt(record, dict(version=2, deployment=deployment, subscription=scope.subscription,
                         tenant=scope.tenant, targets=expected, grants=grants))


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        require(operation == "issuer", "Unknown operation")
        assertion()
    except Exception:
        sys.exit("::error::Azure workload identity verification failed")
