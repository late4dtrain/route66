"""Narrow Azure access for the trusted Terraform jobs. Never echo provider responses."""

import hashlib
import http.client
import json
import os
import re
import subprocess
import time
from datetime import datetime, timezone
from email.utils import formatdate
from urllib.parse import quote

from azure_plan import resource_ids, tags


def require(condition, message):
    if not condition:
        raise ValueError(message)


def capture(*args, **kwargs):
    return subprocess.run(args, capture_output=True, check=True, timeout=kwargs.pop("timeout", 90), **kwargs).stdout


def setting(name, pattern):
    value = os.environ[name]
    require(re.fullmatch(pattern, value), "Invalid setting " + name)
    return value


GUID = r"[a-fA-F0-9]{8}-(?:[a-fA-F0-9]{4}-){3}[a-fA-F0-9]{12}"
SHA = r"[a-f0-9]{40}"
NUMBER = r"[1-9][0-9]{0,19}"
DEPLOYMENT = rf"ci-{NUMBER}-{NUMBER}"
REPOSITORY = "late4dtrain/route66"
ARM = "management.azure.com"


def utc():
    return int(time.time())


def timestamp(seconds):
    return datetime.fromtimestamp(seconds, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def github(path):
    return json.loads(capture("gh", "api", "--method", "GET", f"repos/{REPOSITORY}/{path}"))


class Scope:
    def __init__(self):
        require(os.environ["GITHUB_REPOSITORY"] == REPOSITORY, "Unexpected source repository")
        self.subscription = setting("ARM_SUBSCRIPTION_ID", GUID).lower()
        self.client = setting("ARM_CLIENT_ID", GUID).lower()
        self.tenant = setting("ARM_TENANT_ID", GUID).lower()
        self.repo_id = setting("GITHUB_REPOSITORY_ID", NUMBER)
        self.region = setting("AZURE_TEST_LOCATION", "[a-z][a-z0-9]{1,30}")
        self.group = setting("AZURE_TEST_RESOURCE_GROUP", r"[-a-zA-Z0-9_().]{1,90}")
        backend_group = setting("TERRAFORM_STATE_RESOURCE_GROUP_NAME", r"[-a-zA-Z0-9_().]{1,90}")
        self.account = setting("TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "[a-z0-9]{3,24}")
        self.container = setting("TERRAFORM_STATE_CONTAINER_NAME", "[a-z0-9][a-z0-9-]{1,61}[a-z0-9]")
        require(self.group.lower() != backend_group.lower(), "Test and backend groups must differ")
        require(all(os.environ[key] == expected for key, expected in
                    [("ARM_USE_CLI", "false"), ("ARM_USE_OIDC", "true"), ("ARM_USE_AZUREAD", "true")]),
                "Expected Entra and OIDC authentication")
        self.group_id = f"/subscriptions/{self.subscription}/resourceGroups/{self.group}"
        self.prefix = f"/{self.container}/route66/{self.subscription}/"
        self.host = self.account + ".blob.core.windows.net"
        # Pin the original tenant and storage target across attempts, even when secrets change.
        target = (self.tenant, self.group_id, self.region, backend_group, self.host, self.prefix)
        self.fingerprint = hashlib.sha256("\0".join(target).encode()).hexdigest()
        self.tokens = {}

    def verify(self):
        account = json.loads(capture("az", "account", "show", "-o", "json"))
        require(account["id"].lower() == self.subscription and account["tenantId"].lower() == self.tenant
                and account["user"]["name"].lower() == self.client and account["environmentName"] == "AzureCloud",
                "Unexpected Azure sign-in")
        group = self.management(self.group_id, "2021-04-01")
        require(group["id"].lower() == self.group_id.lower() and group["location"] == self.region,
                "Unapproved group or region")

    def request(self, host, path, body=None, headers=None, missing=False):
        for attempt in range(3):
            try:
                return self._request(host, path, body, headers, missing)
            except (OSError, http.client.HTTPException):
                # Retry reads only. A write may already have committed.
                if body is not None or attempt == 2:
                    raise
                time.sleep(5 * (attempt + 1))

    def _request(self, host, path, body, headers, missing):
        # Direct HTTPS only. Do not follow redirects or return failure bodies to the runner log.
        if host not in self.tokens or self.tokens[host][0] < utc() + 120:
            audience = "https://management.azure.com/" if host == ARM else "https://storage.azure.com/"
            token = json.loads(capture("az", "account", "get-access-token", "--resource", audience, "-o", "json"))
            self.tokens[host] = int(token["expires_on"]), token["accessToken"]
        connection = http.client.HTTPSConnection(host, timeout=45)
        try:
            connection.request("GET" if body is None else "PUT", path, body, {
                "Authorization": "Bearer " + self.tokens[host][1],
                "x-ms-date": formatdate(usegmt=True),
                "x-ms-version": "2023-11-03", **(headers or {})})
            response = connection.getresponse()
            data = response.read(4 * 1024 * 1024)
            require(len(data) < 4 * 1024 * 1024, "Unbounded Azure response")
            if response.status == 404 and missing:
                code = json.loads(data)["error"]["code"] if host == ARM else response.getheader("x-ms-error-code")
                require(code in ("ResourceNotFound", "ParentResourceNotFound", "MessagingEntityNotFound",
                                 "StorageAccountNotFound")
                        if host == ARM else code == "BlobNotFound", "Absence could not be established")
                return None, None
            if response.status == 429 or response.status >= 500:
                raise OSError("Transient Azure request failure")
            require(response.status == (200 if body is None else 201),
                    f"Azure request failed ({response.status}). Check access, locks and concurrent changes")
            if host != ARM:
                require(response.getheader("x-ms-lease-status") != "locked", "Backend lease is active")
                require(response.getheader("ETag"), "Missing blob version")
            return data, response.getheader("ETag")
        finally:
            connection.close()

    def management(self, resource, version, missing=False):
        data, _ = self.request(ARM, quote(resource, safe="/") + "?api-version=" + version, missing=missing)
        return json.loads(data) if data is not None else None

    def read(self, key):
        data, etag = self.request(self.host, self.prefix + key, missing=True)
        # An interrupted Terraform init can leave a zero-length state. Its ETag still marks the key occupied.
        return json.loads(data) if data else None, etag

    def write(self, key, record, etag=None):
        condition = {"If-Match": etag} if etag else {"If-None-Match": "*"}
        _, version = self.request(self.host, self.prefix + key, json.dumps(record).encode(),
                                  {"x-ms-blob-type": "BlockBlob", "Content-Type": "application/json", **condition})
        return version

    def targets(self, deployment):
        ids = resource_ids(self.subscription, self.group, deployment)
        require(ids["storage"].split("/")[-1].lower() != self.account, "Backend name collision")
        return ids

    def inventory(self, record):
        for _ in range(6):
            found = self._inventory(record)
            if found is not None:
                return found
            time.sleep(10)
        raise OSError("Inconsistent Azure inventory")

    def _inventory(self, record):
        expected = record["resources"]
        all_resources = self.management(self.group_id + "/resources", "2021-04-01")
        allowed = {rid.lower() for rid in expected.values()}
        require(not all_resources.get("nextLink") and
                all(item["id"].lower() in allowed for item in all_resources["value"]),
                "Unexpected resources in the dedicated group")
        found = set()
        expected_tags = tags(record["deployment"], record["pr"], record["candidate"],
                             timestamp(record["created"]), timestamp(record["expires"]))
        for key in ("namespace", "storage", "rule"):
            if key == "rule" and "namespace" not in found:
                continue
            version = "2023-05-01" if key == "storage" else "2024-01-01"
            resource = self.management(expected[key], version, missing=True)
            if resource is None:
                continue
            require(resource["id"].lower() == expected[key].lower(), "Azure resource ID mismatch")
            if key != "rule":
                # Policy may append cost or owner tags. Every recorded ownership tag must still match.
                require(resource["location"].replace(" ", "").lower() == self.region
                        and expected_tags.items() <= resource["tags"].items(),
                        "Resource ownership or region mismatch")
            found.add(key)
        # ARM's group listing can lag a successful delete. Never mistake that for confirmed absence.
        observed = {item["id"].lower() for item in all_resources["value"]}
        if observed <= {expected[k].lower() for k in found}:
            return found
        return None
