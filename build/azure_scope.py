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
from urllib.parse import quote, urlencode
from xml.etree import ElementTree as ET

from azure_plan import API_VERSIONS, LOCATION, resource_ids, tags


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
# Pin public GitHub metadata so a transfer or name reuse requires fresh approval.
OWNER_ID = 52351969
REPOSITORY_ID = 889549186
ARM = "management.azure.com"
SQL_API = "2023-08-01"


def is_route66_repository(repo):
    return (isinstance(repo, dict) and repo.get("full_name") == REPOSITORY
            and repo.get("visibility") == "public" and repo.get("private") is False
            and repo.get("default_branch") == "main" and repo.get("archived") is False
            and repo.get("fork") is False and isinstance(repo.get("owner"), dict)
            and type(repo.get("id")) is int and repo["id"] == REPOSITORY_ID
            and type(repo["owner"].get("id")) is int and repo["owner"]["id"] == OWNER_ID)


def require_route66_job():
    require(os.environ.get("GITHUB_REPOSITORY") == REPOSITORY and
            os.environ.get("GITHUB_REPOSITORY_OWNER_ID") == str(OWNER_ID) and
            os.environ.get("GITHUB_REPOSITORY_ID") == str(REPOSITORY_ID), "Unexpected repository identity")


def release_label():
    """Derive the original resource label, never from a dispatch parameter."""
    ref = os.environ["GITHUB_REF"]
    if ref == "refs/heads/main":
        require(os.environ["GITHUB_EVENT_NAME"] in ("workflow_dispatch", "schedule"), "Untrusted main event")
        return "manual"
    require(os.environ["GITHUB_EVENT_NAME"] == "push" and ref.startswith("refs/tags/v"), "Expected a release")
    from release import ReleaseError, release_version
    tag = ref.removeprefix("refs/tags/")
    try:
        require(len(tag) <= 256 and tag == "v" + release_version(tag), "Invalid release tag")
    except ReleaseError as exc:
        raise ValueError("Invalid release tag") from exc
    return tag


def utc():
    return int(time.time())


def timestamp(seconds):
    return datetime.fromtimestamp(seconds, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def github(path):
    return json.loads(capture("gh", "api", "--method", "GET", f"repos/{REPOSITORY}/{path}"))


class Scope:
    def __init__(self):
        require_route66_job()
        self.subscription = setting("ARM_SUBSCRIPTION_ID", GUID).lower()
        self.client = setting("ARM_CLIENT_ID", GUID).lower()
        self.tenant = setting("ARM_TENANT_ID", GUID).lower()
        self.repo_id = str(REPOSITORY_ID)
        self.group = setting("AZURE_TEST_RESOURCE_GROUP", r"[-a-zA-Z0-9_().]{1,90}")
        self.backend_group = setting("TERRAFORM_STATE_RESOURCE_GROUP_NAME", r"[-a-zA-Z0-9_().]{1,90}")
        self.account = setting("TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "[a-z0-9]{3,24}")
        self.container = setting("TERRAFORM_STATE_CONTAINER_NAME", "[a-z0-9][a-z0-9-]{1,61}[a-z0-9]")
        require("--" not in self.container, "Invalid state container")
        require(self.group.lower() != self.backend_group.lower(), "Test and backend groups must differ")
        require(all(os.environ[key] == expected for key, expected in
                    [("ARM_USE_CLI", "false"), ("ARM_USE_OIDC", "true"), ("ARM_USE_AZUREAD", "true")]),
                "Expected Entra and OIDC authentication")
        self.group_id = f"/subscriptions/{self.subscription}/resourceGroups/{self.group}"
        self.prefix = f"/{self.container}/route66/{self.subscription}/"
        self.host = self.account + ".blob.core.windows.net"
        self.tokens = {}

    def fingerprint_for(self, location):
        # Keep the original encoding so older reservations and expiry guards remain verifiable.
        require(isinstance(location, str) and re.fullmatch(LOCATION, location), "Invalid deployment region")
        target = (self.tenant, self.group_id, location, self.backend_group, self.host, self.prefix)
        return hashlib.sha256("\0".join(target).encode()).hexdigest()

    def verify(self):
        account = json.loads(capture("az", "account", "show", "-o", "json"))
        require(account["id"].lower() == self.subscription and account["tenantId"].lower() == self.tenant
                and account["user"]["name"].lower() == self.client and account["environmentName"] == "AzureCloud",
                "Unexpected Azure sign-in")
        group = self.management(self.group_id, "2021-04-01")
        require(group["id"].lower() == self.group_id.lower(), "Unapproved resource group")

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
                if host == ARM:
                    absent = code in ("ResourceNotFound", "ParentResourceNotFound", "MessagingEntityNotFound",
                                      "StorageAccountNotFound", "ServerNotFound")
                else:
                    absent = code == "BlobNotFound"
                require(absent, "Absence could not be established")
                return None, None
            if response.status == 429 or response.status >= 500:
                raise OSError("Transient Azure request failure")
            require(response.status == (200 if body is None else 201),
                    f"Azure request failed ({response.status}). Check access, locks and concurrent changes")
            if host != ARM and not path.startswith(f"/{self.container}?restype=container&comp=list&"):
                require(response.getheader("x-ms-lease-status") != "locked", "Backend lease is active")
                require(response.getheader("ETag"), "Missing blob version")
            return data, response.getheader("ETag")
        finally:
            connection.close()

    def management(self, resource, version, missing=False):
        data, _ = self.request(ARM, quote(resource, safe="/") + "?api-version=" + version, missing=missing)
        return json.loads(data) if data is not None else None

    def read(self, key):
        require(re.fullmatch(rf"records/(?:active|{DEPLOYMENT}|guards/{NUMBER}-{DEPLOYMENT})\.json|{DEPLOYMENT}\.tfstate", key),
                "Invalid deployment blob")
        data, etag = self.request(self.host, self.prefix + key, missing=True)
        # An interrupted Terraform init can leave a zero-length state. Its ETag still marks the key occupied.
        return json.loads(data) if data else None, etag

    def write(self, key, record, etag=None):
        require(re.fullmatch(rf"records/(?:active|{DEPLOYMENT}|guards/{NUMBER}-{DEPLOYMENT})\.json", key), "Invalid deployment record")
        condition = {"If-Match": etag} if etag else {"If-None-Match": "*"}
        _, version = self.request(self.host, self.prefix + key, json.dumps(record).encode(),
                                  {"x-ms-blob-type": "BlockBlob", "Content-Type": "application/json", **condition})
        return version

    def reuse_guards(self):
        # Names encode deadlines, so rolling back active.json cannot hide a newer guard.
        # The backend role has no delete right. Limit listing to this subscription's prefix.
        prefix = self.prefix.split("/", 2)[2] + "records/guards/"
        marker = ""
        seen = set()
        while True:
            query = dict(restype="container", comp="list", prefix=prefix)
            if marker:
                query["marker"] = marker
            data, _ = self.request(self.host, f"/{self.container}?" + urlencode(query))
            root = ET.fromstring(data)
            require(root.tag == "EnumerationResults" and root.findtext("Prefix") == prefix
                    and root.find("Blobs") is not None and root.find("NextMarker") is not None,
                    "Invalid guard listing")
            for blob in root.find("Blobs"):
                name = blob.findtext("Name") or ""
                match = re.fullmatch(re.escape(prefix) + rf"({NUMBER})-({DEPLOYMENT})\.json", name)
                require(blob.tag == "Blob" and match and not blob.findtext("Name", "").startswith("/"),
                        "Unrecognised expiry guard")
                yield int(match[1]), match[2]
            marker = root.findtext("NextMarker")
            if not marker:
                break
            require(marker not in seen and len(seen) < 100, "Incomplete guard listing")
            seen.add(marker)

    def targets(self, deployment, release="manual"):
        ids = resource_ids(self.subscription, self.group, deployment, release)
        require(ids["storage"].split("/")[-1].lower() != self.account, "Backend name collision")
        return ids

    def inventory(self, record, *, complete=False):
        for _ in range(6):
            found = self._inventory(record)
            if found is not None and (not complete or found == record["resources"].keys()):
                return found
            time.sleep(10)
        raise OSError("Inconsistent Azure inventory")

    def _inventory(self, record):
        expected = record["resources"]
        all_resources = self.management(self.group_id + "/resources", "2021-04-01")
        allowed = {rid.lower() for rid in expected.values()}
        master = expected["sql_server"].lower() + "/databases/master"
        allowed.add(master)
        require(not all_resources.get("nextLink") and
                all(item["id"].lower() in allowed for item in all_resources["value"]),
                "Unexpected resources in the dedicated group")
        found = set()
        expected_tags = tags(record["deployment"], record["candidate"],
                             timestamp(record["created"]), timestamp(record["expires"]), record["release"])

        def owned(key, resource):
            require(resource["id"].lower() == expected[key].lower(), "Azure resource ID mismatch")
            if key.endswith("_firewall"):
                props = resource["properties"]
                address = record["sql_" + key.split("_")[0] + "_ipv4"]
                require(props["startIpAddress"] == props["endIpAddress"] == address,
                        "Unexpected SQL network access")
            else:
                # Policy may append cost or owner tags. Every recorded ownership tag must still match.
                require(resource["location"].replace(" ", "").lower() == record["location"]
                        and expected_tags.items() <= resource["tags"].items(),
                        "Resource ownership or region mismatch")
            found.add(key)

        for key in ("namespace", "storage", "sql_server"):
            resource = self.management(expected[key], API_VERSIONS.get(key, SQL_API), missing=True)
            if resource is not None:
                owned(key, resource)
        if "sql_server" in found:
            # ARM's generic group listing may omit SQL children. Never cascade
            # a server delete across an unrecognised database or firewall rule.
            keys = {rid.lower(): key for key, rid in expected.items()}
            for collection, allowed_children in (("databases", {"sql_database"}),
                                                  ("firewallRules", {"setup_firewall", "test_firewall"})):
                children = self.management(expected["sql_server"] + "/" + collection, SQL_API)
                require(not children.get("nextLink"), "Incomplete SQL inventory")
                for item in children["value"]:
                    rid = item["id"].lower()
                    if rid == master and collection == "databases":
                        continue
                    key = keys.get(rid)
                    require(key in allowed_children and key not in found, "Unexpected SQL child")
                    owned(key, item)
        # ARM's group listing can lag a successful delete. Never mistake that for confirmed absence.
        observed = {item["id"].lower() for item in all_resources["value"]}
        if "sql_server" in found:
            observed.discard(master)
        if observed <= {expected[k].lower() for k in found}:
            return found
        return None

    def verify_services(self, record):
        ids = record["resources"]
        bus = self.management(ids["namespace"], API_VERSIONS["namespace"])["properties"]
        tables = self.management(ids["storage"], API_VERSIONS["storage"])["properties"]
        require(bus["disableLocalAuth"] is True and bus["minimumTlsVersion"] == "1.2" and
                tables["allowSharedKeyAccess"] is False and tables["allowBlobPublicAccess"] is False and
                tables["supportsHttpsTrafficOnly"] is True and tables["minimumTlsVersion"] == "TLS1_2",
                "Unexpected service authentication or transport settings")
        server = ids["sql_server"]
        sql = self.management(server, SQL_API)["properties"]
        admin = self.management(server + "/administrators/ActiveDirectory", SQL_API)["properties"]
        auth = self.management(server + "/azureADOnlyAuthentications/Default", SQL_API)["properties"]
        db = self.management(ids["sql_database"], SQL_API)
        require(auth["azureADOnlyAuthentication"] is True and sql["minimalTlsVersion"] == "1.2" and
                admin["sid"].lower() == record["sql_admin_id"] and admin["tenantId"].lower() == self.tenant and
                db["sku"]["tier"] == "Basic" and 0 < db["properties"]["maxSizeBytes"] <= 2 * 1024 ** 3,
                "Unexpected SQL authentication, service tier or database size")
