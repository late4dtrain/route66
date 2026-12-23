"""Verify the real backend using the operator's single-use synthetic fixtures."""

import hashlib
import json
import re
import uuid
from urllib.parse import urlencode
from xml.etree import ElementTree

from azure_scope import GUID, NUMBER, require
from state_access import unique_fields
from state_backend import run_backend


DENIED = (403, "AuthorizationPermissionMismatch")
BLOCK = {"x-ms-blob-type": "BlockBlob"}


def fixtures(subscription, nonce, other):
    """Paths are derived here. Neither the operator nor a workflow input supplies an arbitrary path."""
    require(re.fullmatch(GUID, subscription) and subscription == subscription.lower()
            and re.fullmatch("[a-f0-9]{32}", nonce), "Invalid fixture identity")
    require(other is None or (re.fullmatch("[a-z0-9][a-z0-9-]{1,61}[a-z0-9]", other)
                              and "--" not in other), "Invalid sibling container")
    filename = f"probes/route66-isolation-{nonce}.txt"
    result = [(None, f"{prefix}/{filename}") for prefix in (
        f"route66-admin/{subscription}", f"route66/{subscription}x", f"Route66/{subscription}")]
    if other:
        result.append((other, f"route66/{subscription}/{filename}"))
    return result


def _list(request, prefix):
    names, seen = [], set()
    marker = ""
    for index in range(200):
        # Exercise continuation on the small first-use inventory too.
        page_size = 2 if index < 2 else 10
        query = dict(restype="container", comp="list", prefix=prefix, maxresults=page_size)
        if marker:
            query["marker"] = marker
        status, _, _, data = request("GET", "?" + urlencode(query))
        require(status == 200, "Expected scoped listing")
        root = ElementTree.fromstring(data)
        require(root.tag == "EnumerationResults" and root.findtext("Prefix") == prefix
                and root.find("Blobs") is not None, "Wrong listing scope")
        page = [item.findtext("Name") for item in root.find("Blobs")]
        require(len(page) <= page_size and all(name and name.startswith(prefix) for name in page),
                "Unexpected listing result")
        names.extend(page)
        marker = root.findtext("NextMarker")
        if marker == "":
            require(len(set(names)) == len(names), "Repeated listing result")
            return names
        require(marker and marker not in seen, "Invalid continuation")
        seen.add(marker)
    raise ValueError("Incomplete listing")


def _exercise_lease(request, path):
    def write(payload, **headers):
        return request("PUT", path, body=payload, headers=BLOCK | headers)

    status, _, first, _ = write(b"first", **{"If-None-Match": "*"})
    require(status == 201 and first and first != "*", "Expected an unused fixture")
    status, _, current, _ = write(b"second", **{"If-Match": first})
    require(status == 201 and current and current not in (first, "*"), "Conditional update failed")
    require(write(b"stale", **{"If-Match": first})[:2] == (412, "ConditionNotMet"), "Stale write accepted")
    lease = str(uuid.uuid4())
    action = "x-ms-lease-action"
    acquire = {action: "acquire", "x-ms-lease-duration": "60", "x-ms-proposed-lease-id": lease}
    target = path + "?comp=lease"
    require(request("PUT", target, headers=acquire | {"If-Match": current})[0] == 201, "Lease failed")
    held = {"x-ms-lease-id": lease}
    try:
        require(write(b"unlocked", **{"If-Match": current})[:2] == (412, "LeaseIdMissing"),
                "Competing write was not refused")
        require(request("PUT", path + "?comp=metadata", headers=held | {"x-ms-meta-route66": "probe"})[0] == 200,
                "Leased metadata update failed")
        status, _, last, _ = write(b"locked", **held)
        require(status == 201 and last and last != "*", "Leased write failed")
    finally:
        require(request("PUT", target, headers=held | {action: "release"})[0] == 200, "Lease release failed")
    status, _, version, _ = write(b"released", **{"If-Match": last})
    require(status == 201 and version and version != last, "Lease still active")
    status, _, received, body = request("GET", path)
    require(status == 200 and received == version and body == b"released", "Readback failed")


def _verify_neighbour(request, other, path, etag):
    match = {"If-Match": etag}
    for method, suffix, headers in (
            ("GET", "", match), ("HEAD", "", match),
            ("PUT", ".new", BLOCK | {"If-None-Match": "*"}),
            ("PUT", "", BLOCK | match),
            ("PUT", "?comp=metadata", match | {"x-ms-meta-route66": "probe"}),
            ("PUT", "?comp=lease", match | {"x-ms-lease-action": "acquire", "x-ms-lease-duration": "15"})):
        require(request(method, path + suffix, headers=headers, other=other)[:2] == DENIED,
                "Expected explicit fixture access denial")


def run_drill(subscription, run, container, digest, request):
    require(re.fullmatch(GUID, subscription) and subscription == subscription.lower()
            and re.fullmatch(rf"ci-{NUMBER}-1", run) and re.fullmatch("[a-f0-9]{64}", digest),
            "Invalid isolation check")
    prefix = f"route66/{subscription}/"
    proof = prefix + f"probes/{digest}.json"
    status, _, _, raw = request("GET", proof)
    require(status == 200 and hashlib.sha256(raw).hexdigest() == digest, "Fixture review mismatch")
    data = json.loads(raw, object_pairs_hook=unique_fields)
    require(set(data) == {"nonce", "other", "etags", "guards"} and data["other"] != container,
            "Invalid fixture inventory")
    targets = fixtures(subscription, data["nonce"], data["other"])
    require(type(data["etags"]) is list and len(data["etags"]) == len(targets)
            and all(isinstance(v, str) and re.fullmatch(r'"[a-zA-Z0-9-]{1,80}"', v) for v in data["etags"]),
            "Invalid fixture list")
    guards = _list(request, prefix + "records/guards/")
    require(hashlib.sha256("\n".join(sorted(guards)).encode()).hexdigest() == data["guards"],
            "Guard history differs from the operator inventory")
    # A fresh run ID must not authorize a second use of the same reviewed neighbours.
    status, _, _, _ = request("PUT", prefix + f"probes/{digest}.used", body=run.encode(),
                              headers=BLOCK | {"If-None-Match": "*"})
    require(status == 201, "Inventory is already claimed or unavailable")
    _exercise_lease(request, prefix + f"probes/{run}-lease.txt")
    require(proof in _list(request, prefix), "Incomplete scoped listing")
    print("Verified conditional writes, lease enforcement, release and scoped listing.", flush=True)
    for key in ("bootstrap", "access-main", "access-release"):
        query = urlencode(dict(restype="container", comp="list", maxresults=1,
                               prefix=f"route66-admin/{subscription}/{key}.tfstate"))
        require(request("GET", "?" + query)[:2] == DENIED, "Administrator list was not refused")
    for (other, path), etag in zip(targets, data["etags"], strict=True):
        _verify_neighbour(request, other, path, etag)
    print("Verified explicit denials on the disposable neighbouring fixtures.", flush=True)
    key = prefix + run + ".tfstate"
    require(not _list(request, key), "State key or workspace already exists")
    print("Verified an unused state key and workspace prefix.", flush=True)
    run_backend(subscription, run)
    print("Verified empty state. Checking the final key inventory.", flush=True)
    require(_list(request, key) == [key], "Missing or unexpected backend state")
    print("Verified Terraform locking, contention, reopen and empty state.")
