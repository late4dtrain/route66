"""Consume the independent operator's attestations. This job cannot issue or change role assignments."""

import http.client
import ipaddress
import json
import os
import re
import subprocess
import sys
import time
import uuid
from contextlib import closing
from urllib.parse import urlencode, urlsplit

from azure_scope import DEPLOYMENT, GUID, NUMBER, REPOSITORY, SHA, Scope, capture, require, setting, utc
from live_identity import AUDIENCES, CANDIDATE, claims, environment, targets, validate_grant
from local_services import clean_env

ISSUER = "https://token.actions.githubusercontent.com"
EXCHANGE = "api://AzureADTokenExchange"
SCOPES = {"sender": "namespace", "receiver": "namespace", "setup": "namespace", "tables": "storage"}
TRUSTED_REF = r"refs/heads/main|refs/tags/v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?"


def subject():
    owner = setting("GITHUB_REPOSITORY_OWNER_ID", NUMBER)
    repo = setting("GITHUB_REPOSITORY_ID", NUMBER)
    ref = setting("GITHUB_REF", TRUSTED_REF)
    require(os.environ["GITHUB_REPOSITORY"] == REPOSITORY and
            ((ref == "refs/heads/main" and os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch")
             or (ref.startswith("refs/tags/") and os.environ["GITHUB_EVENT_NAME"] == "push")),
            "Unapproved trust boundary")
    return f"repo:late4dtrain@{owner}/route66@{repo}:ref:{ref}"


def fetch(host, path, headers=None, body=None):
    # Never follow redirects with assertions, access tokens or runner credentials.
    with closing(http.client.HTTPSConnection(host, timeout=15)) as connection:
        connection.request("POST" if body else "GET", path, body=body, headers=headers or {})
        response = connection.getresponse()
        require(response.status == 200, "Request denied")
        data = response.read(32769)
        require(len(data) <= 32768, "Response too large")
        return data


def check_egress(name):
    expected = ipaddress.IPv4Address(os.environ[name])
    require(expected.is_global and not expected.is_multicast, "Unapproved runner network")
    for host in ("api.ipify.org", "checkip.amazonaws.com"):
        require(ipaddress.IPv4Address(fetch(host, "/").decode("ascii").strip()) == expected,
                "Runner must use the approved static egress")


def assertion():
    url = urlsplit(os.environ["ACTIONS_ID_TOKEN_REQUEST_URL"])
    require(url.scheme == "https" and url.hostname.endswith(".actions.githubusercontent.com")
            and url.port in (None, 443) and not url.username, "Unexpected OIDC issuer endpoint")
    path = url.path + "?" + "&".join(filter(None, (url.query, urlencode({"audience": EXCHANGE}))))
    header = {"Authorization": "Bearer " + os.environ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]}
    token = json.loads(fetch(url.hostname, path, header))["value"]
    expected = dict(iss=ISSUER, aud=EXCHANGE, sub=subject(), repository=REPOSITORY,
                    repository_id=os.environ["GITHUB_REPOSITORY_ID"],
                    repository_owner_id=os.environ["GITHUB_REPOSITORY_OWNER_ID"], ref=os.environ["GITHUB_REF"],
                    sha=setting("GITHUB_SHA", SHA), event_name=os.environ["GITHUB_EVENT_NAME"],
                    run_id=setting("GITHUB_RUN_ID", NUMBER), run_attempt=setting("GITHUB_RUN_ATTEMPT", NUMBER))
    actual = claims(token)
    require(all(actual.get(k) == v for k, v in expected.items()) and utc() < actual["exp"],
            "Unexpected GitHub assertion")
    return token


def exchange(role, tenant, identity):
    body = urlencode(dict(client_id=identity["client"], grant_type="client_credentials",
                          scope=AUDIENCES[role] + "/.default", client_assertion=assertion(),
                          client_assertion_type="urn:ietf:params:oauth:client-assertion-type:jwt-bearer")).encode()
    result = json.loads(fetch("login.microsoftonline.com", f"/{tenant}/oauth2/v2.0/token",
                              {"Content-Type": "application/x-www-form-urlencoded"}, body))
    token = result["access_token"]
    grant = dict(token=token, principal=identity["principal"], client=identity["client"],
                 expires=claims(token)["exp"])
    validate_grant(role, tenant, grant, minimum=900)
    return grant


def control(scope, path="active.json", *, waiting=False):
    account = setting("AZURE_BOOTSTRAP_ACCOUNT", "[a-z0-9]{3,24}")
    container = setting("AZURE_BOOTSTRAP_CONTAINER", "[a-z0-9][a-z0-9-]{1,61}[a-z0-9]")
    require(account != scope.account, "Independent state boundary required")
    data, _ = scope.request(account + ".blob.core.windows.net",
                            f"/{container}/route66/{scope.subscription}/{path}", missing=waiting)
    if waiting and data is None:
        return None
    item = json.loads(data)
    require(isinstance(item, dict), "Malformed bootstrap attestation")
    return item


def check_identities(scope, item):
    require(set(item) == {"deployment", "candidate", "tenant", "subscription", "phase", "subject",
                          "identities", "grants"} and item["subscription"] == scope.subscription
            and item["tenant"] == scope.tenant, "Independent approval does not match the deployment")
    suffix = targets(scope.subscription, item["deployment"])["servicebus_namespace"].split(".")[0][-20:]
    identities = item["identities"]
    require(set(identities) == set(AUDIENCES), "Unknown bootstrap roles")
    for role, identity in identities.items():
        require(set(identity) == {"client", "principal", "name"} and
                identity["name"] == f"r66-{suffix}-{role.replace('_', '-')}" and
                all(re.fullmatch(GUID, identity[k]) and identity[k] == identity[k].lower() and uuid.UUID(identity[k]).int
                    for k in ("client", "principal")), "Invalid role identity")
    for key in ("client", "principal"):
        require(len({v[key] for v in identities.values()}) == len(identities), "Identity must be role specific")
    require(scope.client not in {v["client"] for v in identities.values()}, "Provisioner cannot be a data identity")
    return suffix, identities


def validate(scope, record, item, phase):
    suffix, identities = check_identities(scope, item)
    require(item["deployment"] == record["deployment"] and item["candidate"] == record["candidate"]
            and item["phase"] == phase and item["subject"] == subject(),
            "Independent approval does not match the deployment")
    admin = identities["sql_setup"]
    require(record.get("sql_admin_id", admin["principal"]) == admin["principal"] and
            record.get("sql_admin_login", admin["name"]) == admin["name"], "Wrong SQL administrator")
    expected = {}
    if phase == "active":
        for role, resource in SCOPES.items():
            assignment = uuid.uuid5(uuid.NAMESPACE_URL, f"route66/{suffix}/{role}")
            expected[role] = record["resources"][resource] + "/providers/Microsoft.Authorization/roleAssignments/" + str(assignment)
    require({k: v.lower() for k, v in item["grants"].items()} == {k: v.lower() for k, v in expected.items()},
            "Grant scope mismatch")
    return identities


def await_phase(scope, deployment, phase):
    deadline = time.monotonic() + 300
    while time.monotonic() < deadline:
        item = control(scope, waiting=phase == "prepared")
        if item is None and phase == "prepared":
            # On the very first admission the operator may still be reserving
            # the bootstrap. Only wait on an explicit BlobNotFound response.
            time.sleep(10)
            continue
        require(isinstance(item, dict) and {"deployment", "phase", "candidate"} <= item.keys(),
                "Malformed bootstrap pointer")
        if phase == "clean" and item["deployment"] != deployment:
            # A cleanup retry can see the next reservation. The caller must
            # verify that pointer and the original immutable history separately.
            return item
        if item["deployment"] == deployment and item["phase"] == phase:
            return item
        require(item["phase"] == "clean" or item["deployment"] == deployment,
                "Another bootstrap deployment is active")
        time.sleep(10)
    raise TimeoutError("Operator confirmation missing")


def prepare_settings(scope, deployment):
    check_egress("AZURE_SQL_SETUP_IPV4")
    item = await_phase(scope, deployment, "prepared")
    record = dict(deployment=deployment, candidate=setting("CANDIDATE_SHA", SHA))
    identity = validate(scope, record, item, "prepared")["sql_setup"]
    os.environ.update(AZURE_SQL_ADMIN_ID=identity["principal"], AZURE_SQL_ADMIN_LOGIN=identity["name"])


def before_apply(record):
    scope = Scope()
    validate(scope, record, control(scope), "prepared")


def probe_sql(tenant, identities, endpoints):
    # Only this trusted, separately compiled tool can receive the setup identity.
    for operation in ("setup", "runtime", "schema"):
        role = "sql_" + operation
        grant = exchange(role, tenant, identities[role])
        env = clean_env() | environment(role, tenant, endpoints, grant)
        if operation == "setup":
            env.update(ROUTE66_LIVE_SQL_RUNTIME_CLIENT_ID=identities["sql_runtime"]["client"],
                       ROUTE66_LIVE_SQL_SCHEMA_CLIENT_ID=identities["sql_schema"]["client"])
        capture("dotnet", "build/live-sql-probe/bin/Release/net10.0/LiveSqlProbe.dll", operation,
                env=env, timeout=195)


def authorize(record, endpoints):
    from azure_handoff import encrypt
    scope = Scope()
    deployment = record["deployment"]
    expected = targets(scope.subscription, deployment)
    ids = {key: record["resources"][role] for key, role in
           (("servicebus_namespace_id", "namespace"), ("storage_account_id", "storage"),
            ("sql_server_id", "sql_server"), ("sql_database_id", "sql_database"))}
    require(set(endpoints) == set(expected) | set(ids) and
            all(endpoints[k] == v for k, v in expected.items()) and
            all(endpoints[k].lower() == v.lower() for k, v in ids.items()), "Unexpected Terraform output")
    item = await_phase(scope, deployment, "active")
    identities = validate(scope, record, item, "active")
    deadline = time.monotonic() + 240
    while True:
        try:
            probe_sql(scope.tenant, identities, expected)
            grants = {role: exchange(role, scope.tenant, identities[role]) for role in sorted(CANDIDATE)}
            break
        except (OSError, subprocess.CalledProcessError, ValueError):
            if time.monotonic() >= deadline:
                raise
            time.sleep(15)
    require(control(scope) == item and utc() < record["expires"] - 1800, "Grant changed or expired")
    encrypt(record, dict(version=2, deployment=deployment, subscription=scope.subscription,
                         tenant=scope.tenant, targets=expected, grants=grants))


def clean(item, record):
    fields = {"phase", "identities", "grants", "verified_absent", "deployment", "candidate"}
    require(isinstance(item, dict) and set(item) == fields
            and item["phase"] == "clean" and item["identities"] == {} and item["grants"] == {}
            and item["verified_absent"] is True and re.fullmatch(DEPLOYMENT, item["deployment"])
            and re.fullmatch(SHA, item["candidate"]), "Bootstrap cleanup is not confirmed")
    if record:
        require(item.get("deployment") == record["deployment"] and item.get("candidate") == record["candidate"],
                "Wrong bootstrap cleanup evidence")


def verify_clean(record):
    # A completed plan never had a grant record. A new, separately approved
    # identity set may already be waiting when the next reservation starts.
    if record and record["operation"] == "plan" and record["phase"] == "clean":
        return
    scope = Scope()
    if record is None or record["operation"] == "plan":
        clean(control(scope), None)
    else:
        deployment = record["deployment"]
        require(re.fullmatch(DEPLOYMENT, deployment), "Invalid deployment")
        clean(control(scope, f"records/{deployment}.json"), record)


def check_successor(scope, record, item):
    deployment = item["deployment"]
    require(re.fullmatch(DEPLOYMENT, deployment) and re.fullmatch(SHA, item["candidate"])
            and targets(scope.subscription, deployment) != targets(scope.subscription, record["deployment"]),
            "Invalid successor deployment")
    history = f"records/{deployment}.json"
    if item["phase"] == "clean":
        clean(item, None)
        require(control(scope, history) == item, "Conflicting successor history")
    elif item["phase"] == "reserved":
        require(set(item) == {"deployment", "candidate", "phase"}, "Unexpected reservation")
    elif item["phase"] == "prepared":
        # Recovery can run on scheduled main after a tag. The new subject
        # must still belong to this repository and an eligible ref.
        owner = setting("GITHUB_REPOSITORY_OWNER_ID", NUMBER)
        repo = setting("GITHUB_REPOSITORY_ID", NUMBER)
        prefix = f"repo:late4dtrain@{owner}/route66@{repo}:ref:"
        _, roles = check_identities(scope, item)
        require(item["subject"].startswith(prefix) and re.fullmatch(TRUSTED_REF, item["subject"][len(prefix):])
                and item["grants"] == {} and record["sql_admin_id"] not in {role["principal"] for role in roles.values()},
                "Unverified successor identities or grants")
    else:
        raise ValueError("Another bootstrap deployment may still have grants")
    if item["phase"] != "clean":
        require(control(scope, history, waiting=True) is None, "Conflicting successor history")


def revoke(record):
    if record["operation"] == "plan":
        verify_clean(record)
        return
    scope = Scope()
    item = await_phase(scope, record["deployment"], "clean")
    if item["deployment"] == record["deployment"]:
        clean(item, record)
        verify_clean(record)
        return
    check_successor(scope, record, item)
    verify_clean(record)
    require(control(scope) == item, "Bootstrap pointer changed during recovery")


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        if operation == "network":
            check_egress("AZURE_SQL_TEST_IPV4")
        elif operation == "issuer":
            assertion()
        else:
            raise ValueError("Unknown operation")
    except Exception:
        sys.exit("::error::Unable to verify Azure admission prerequisites.")
