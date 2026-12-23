"""Exercise the real runner address exchange using only synthetic grants and no Azure access."""

import base64
import copy
import json
import os
import sys

import azure_access
import azure_handoff as handoff
from azure_scope import require, utc
from live_identity import AUDIENCES, CANDIDATE, targets, validate_manifest


def synthetic(issued):
    # Structurally representative, deliberately unsigned and unusable outside this test.
    deployment = handoff.deployment()
    tenant = "00000000-0000-0000-0000-000000000001"
    grants = {}
    for index, role in enumerate(sorted(CANDIDATE), 1):
        client, principal = [f"00000000-0000-0000-0000-{number:012d}" for number in (index + 10, index + 20)]
        data = dict(iss=f"https://sts.windows.net/{tenant}/", tid=tenant, oid=principal, appid=client,
                    aud=AUDIENCES[role], nbf=issued - 60, exp=issued + 3600)
        payload = base64.urlsafe_b64encode(json.dumps(data).encode()).decode().rstrip("=")
        grants[role] = dict(principal=principal, client=client, expires=data["exp"],
                            token=f"preflight-marker.{payload}.invalid")
    return dict(version=2, deployment=deployment, subscription=tenant, tenant=tenant,
                targets=targets(tenant, deployment), grants=grants)


def exercise():
    now = utc()
    first = synthetic(now)
    renewed = synthetic(now + 1)
    for manifest in (first, renewed):
        validate_manifest(manifest, handoff.deployment())
    require(first["grants"]["bus"]["token"] != renewed["grants"]["bus"]["token"], "No renewal")
    swapped = copy.deepcopy(first)
    swapped["grants"]["bus"] = first["grants"]["tables"]
    for invalid in (synthetic(now - 3601), swapped, dict(first, version=1), dict(first, deployment="ci-0-0")):
        try:
            validate_manifest(invalid, handoff.deployment())
        except ValueError:
            continue
        raise ValueError("Synthetic negative check failed")


def run(operation):
    context = handoff.binding()
    require(os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and os.environ["GITHUB_REF"] == "refs/heads/main"
            and context["GITHUB_WORKFLOW_REF"].endswith("/azure-preflight.yml@refs/heads/main")
            and context["GITHUB_SHA"] == context["CANDIDATE_SHA"],
            "Preflight requires a manual run on main")
    if operation == "send":
        setup = azure_access.observe_egress()
        test = handoff.test_ipv4()
        require(setup != test, "Runners share an address")
        exercise()
        require(azure_access.observe_egress() == setup, "Setup egress changed")
        handoff.encrypt(dict(candidate=context["CANDIDATE_SHA"], deployment=handoff.deployment(),
                             sql_setup_ipv4=setup, sql_test_ipv4=test, release="manual", expires=utc() + 600),
                        synthetic(utc()))
    elif operation == "receive":
        with handoff.verified_payload() as packet:
            require(packet == synthetic(packet["grants"]["bus"]["expires"] - 3600), "Unexpected preflight payload")
    else:
        raise ValueError("Unknown preflight operation")


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        run(operation)
    except Exception:
        sys.exit("::error::Synthetic handoff preflight failed.")
