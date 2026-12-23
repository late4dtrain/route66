"""Exercise the real runner key exchange using only synthetic grants and no Azure access."""

import copy
import os
import sys

import azure_handoff as handoff
from azure_scope import require, utc
from live_identity import CANDIDATE, targets, token_response, validate_manifest


def synthetic(issued):
    # Structurally representative, deliberately unsigned and unusable outside this test.
    deployment = handoff.deployment()
    tenant = "00000000-0000-0000-0000-000000000001"
    grants = {}
    for index, role in enumerate(sorted(CANDIDATE), 1):
        client, principal = [f"00000000-0000-0000-0000-{number:012d}" for number in (index + 10, index + 20)]
        response = dict(token_type="Bearer", expires_in=3600, access_token=f"preflight-{role}-{issued}+/=")
        grants[role] = token_response(role, tenant, dict(client=client, principal=principal), response, issued)
    return dict(version=3, deployment=deployment, subscription=tenant, tenant=tenant,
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
    expired = copy.deepcopy(first)
    expired["grants"]["bus"]["expires"] = now - 1
    for invalid in (expired, swapped, dict(first, version=1), dict(first, deployment="ci-0-0")):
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
        handoff.validate_recipient()
        exercise()
        handoff.encrypt(dict(candidate=context["CANDIDATE_SHA"], deployment=handoff.deployment(),
                             release="manual", expires=utc() + 600),
                        synthetic(utc()))
    elif operation == "receive":
        packet = handoff.decrypt()
        require(packet == synthetic(packet["grants"]["bus"]["expires"] - 3600), "Unexpected preflight payload")
    else:
        raise ValueError("Unknown preflight operation")


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        run(operation)
    except Exception:
        sys.exit("::error::Synthetic handoff preflight failed.")
