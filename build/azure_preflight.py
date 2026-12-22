"""Exercise the live handoff with fixed synthetic values and no Azure access."""

import os
import sys

import azure_handoff as handoff
from azure_scope import require, utc


NAMESPACE = "route66-tests-" + "0" * 20
ACCOUNT = "r66t" + "0" * 20
MARKERS = {
    "servicebus_connection_string": "preflight-servicebus",
    "storage_connection_string": "preflight-storage",
}


def run(operation):
    context = handoff.binding()
    require(os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and os.environ["GITHUB_REF"] == "refs/heads/main"
            and context["PR_NUMBER"] == "0"
            and context["GITHUB_SHA"] == context["BASE_SHA"] == context["HEAD_SHA"] == context["CANDIDATE_SHA"],
            "Preflight requires a manual run on main")
    if operation == "send":
        resources = dict(namespace="/namespaces/" + NAMESPACE, storage="/storageAccounts/" + ACCOUNT)
        handoff.encrypt(dict(candidate=context["CANDIDATE_SHA"], resources=resources, expires=utc() + 600), MARKERS)
    elif operation == "receive":
        packet = handoff.decrypt()
        require(packet["namespace"] == NAMESPACE and packet["account"] == ACCOUNT and packet["credentials"] == MARKERS,
                "Unexpected preflight payload")
    else:
        raise ValueError("Unknown preflight operation")


if __name__ == "__main__":
    try:
        operation, = sys.argv[1:]
        run(operation)
    except Exception:
        sys.exit("::error::Synthetic handoff preflight failed.")
