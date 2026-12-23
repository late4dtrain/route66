"""Opt-in Blob verification. Never log paths, tokens, or service responses."""

import hashlib
import http.client
import json
import os
import re
from contextlib import closing
from email.utils import formatdate
from urllib.parse import urlencode
from xml.etree import ElementTree

from azure_scope import DEPLOYMENT, GUID, NUMBER, capture, require, require_route66_job, setting
from live_identity import claims, validate_state_grant as validate_grant
from state_access import review_bytes


def probe(subscription, run, request):
    require(re.fullmatch(GUID, subscription) and subscription == subscription.lower()
            and re.fullmatch(DEPLOYMENT, run), "Invalid probe target")
    prefix = f"route66/{subscription}/"
    name = prefix + f"probes/{run}.txt"
    marker = b"Route66 synthetic storage check"
    status, _, etag, _ = request("PUT", name, body=marker,
                                 headers={"If-None-Match": "*", "x-ms-blob-type": "BlockBlob"})
    require(status == 201 and etag and etag != "*", "Expected a newly created fixture")
    status, _, version, data = request("GET", name)
    require(status == 200 and etag == version and data == marker, "Fixture read failed")

    def listing(value):
        query = dict(restype="container", comp="list", maxresults=1)
        if value is not None:
            query["prefix"] = value
        return request("GET", "?" + urlencode(query))

    status, _, _, data = listing(name)
    require(status == 200, "Permitted list failed")
    result = ElementTree.fromstring(data)
    require(result.tag == "EnumerationResults" and result.findtext("Prefix") == name
            and [n.text for n in result.findall("Blobs/Blob/Name")] == [name]
            and result.findtext("NextMarker") == "", "Unexpected listing")
    denied = (403, "AuthorizationPermissionMismatch")
    sibling = ("1" if subscription.startswith("0") else "0") + subscription[1:]
    for other in (None, "", "route66/", prefix[:-1], prefix[:-1] + "x/", prefix.capitalize(), f"route66/{sibling}/",
                  "route66-admin/", f"route66-admin/{subscription}/", "unrelated/"):
        require(listing(other)[:2] == denied, "Expected an explicit list denial")
    # Never attempt a write outside the dedicated probe directory.
    require(request("DELETE", name, headers={"If-Match": etag})[:2] == denied,
            "Expected an explicit delete denial")


def main():
    require_route66_job()
    require(os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and os.environ["GITHUB_REF"] == "refs/heads/main"
            and os.environ["GITHUB_REF_PROTECTED"] == "true"
            and os.environ["RUNNER_ENVIRONMENT"] == "github-hosted", "Unexpected context")
    run = "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", "1")
    account = setting("TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "[a-z0-9]{3,24}")
    container = setting("TERRAFORM_STATE_CONTAINER_NAME", "[a-z0-9][a-z0-9-]{1,61}[a-z0-9]")
    subscription = setting("ARM_SUBSCRIPTION_ID", GUID).lower()
    drill = os.environ.get("DRILL_SHA256", "")
    require(not drill or re.fullmatch("[a-f0-9]{64}", drill), "Invalid drill digest")
    token = json.loads(capture("az", "account", "get-access-token", "--resource",
                               "https://storage.azure.com/", "-o", "json"))["accessToken"]
    identity = claims(token)
    # Pin the actual principal and full storage scope to the independent operator review.
    reviewed = review_bytes(subscription_id=subscription, principal_id=identity["oid"],
                            resource_group=os.environ["TERRAFORM_STATE_RESOURCE_GROUP_NAME"],
                            storage_account=account, container=container)
    require(hashlib.sha256(reviewed).hexdigest() == setting("REVIEW_SHA256", "[a-f0-9]{64}"),
            "Principal or storage scope differs from the review")
    # Blob and Table data tokens share the Azure Storage audience.
    validate_grant("tables", setting("ARM_TENANT_ID", GUID).lower(),
                   dict(principal=identity["oid"], client=setting("ARM_CLIENT_ID", GUID).lower(),
                        token=token, expires=identity["exp"]))

    def request(method, path, *, body=None, headers=None, other=None):
        target = "/" + (other or container) + ("" if path.startswith("?") else "/") + path
        with closing(http.client.HTTPSConnection(account + ".blob.core.windows.net", timeout=15)) as client:
            client.request(method, target, body, {"Authorization": "Bearer " + token,
                           "x-ms-date": formatdate(usegmt=True), "x-ms-version": "2023-11-03", **(headers or {})})
            response = client.getresponse()
            return (response.status, response.getheader("x-ms-error-code"), response.getheader("ETag"),
                    response.read(65536) if response.status == 200 else b"")

    probe(subscription, run, request)
    if drill:
        from state_drill import run_drill
        run_drill(subscription, run, container, drill, request)


if __name__ == "__main__":
    try:
        main()
    except Exception:
        raise SystemExit("Storage check failed. Stop activation and review the synthetic fixture.") from None
    print("Synthetic create, read and list passed. Broader lists and deletion were denied.")
