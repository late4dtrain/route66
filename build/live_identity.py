"""Validate a short-lived, run-specific data-plane grant. No ambient Azure credential chain."""

import base64
import hashlib
import json
import re

from azure_plan import resource_names
from azure_scope import DEPLOYMENT, GUID, require, utc


# Upper bound for the three federated test identities, independent of the
# deployment TTL and the separately validated state principal.
MAX_LIFETIME = 24 * 60 * 60
AUDIENCES = {
    "bus": "https://servicebus.azure.net",
    "bus_admin": "https://servicebus.azure.net",
    "tables": "https://storage.azure.com",
}
CANDIDATE = frozenset({"bus_admin", "bus", "tables"})


def targets(subscription, deployment, release="manual"):
    require(re.fullmatch(GUID, subscription) and re.fullmatch(DEPLOYMENT, deployment), "Invalid target")
    namespace, storage, _ = resource_names(subscription.lower(), deployment, release)
    return {
        "servicebus_namespace": f"{namespace}.servicebus.windows.net",
        "tables_endpoint": f"https://{storage}.table.core.windows.net",
    }


def claims(token):
    # GitHub assertions and the independent state audit only. Never log claims.
    require(isinstance(token, str) and len(token) <= 8192 and
            re.fullmatch(r"[\w-]+\.[\w-]+\.[\w-]+", token, flags=re.ASCII), "Invalid token")
    data = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(data + "=" * (-len(data) % 4)))


def validate_state_grant(role, tenant, grant, *, minimum=120):
    require(set(grant) == {"principal", "client", "expires", "token"} and
            all(re.fullmatch(GUID, value) for value in (tenant, grant["principal"], grant["client"])),
            "Invalid identity")
    c = claims(grant["token"])
    now = utc()
    require(c.get("iss") in (f"https://sts.windows.net/{tenant}/",
                             f"https://login.microsoftonline.com/{tenant}/v2.0") and
            c.get("aud") in (AUDIENCES[role], AUDIENCES[role] + "/") and
            c.get("tid") == tenant and c.get("oid") == grant["principal"] and
            c.get("appid", c.get("azp")) == grant["client"] and
            "scp" not in c and c.get("idtyp", "app") == "app" and
            type(grant["expires"]) is int and c.get("exp") == grant["expires"] and
            0 < c.get("nbf", 0) <= now and now + minimum < c["exp"] <= now + 7200,
            "Unusable data-plane grant")


def binding(role, tenant, grant):
    # Detect accidental swaps inside the encrypted handoff. This is not token authentication.
    fields = [role, AUDIENCES[role], tenant, grant["client"], grant["principal"], grant["expires"], grant["token"]]
    return hashlib.sha256(json.dumps(fields, separators=(",", ":")).encode()).hexdigest()


class GrantRejected(ValueError):
    """Fixed public reason only. Never attach response data."""


def token_response(role, tenant, identity, response, requested):
    # The trusted caller selects the tenant endpoint, scope and audited client. Azure owns
    # the access token format. Start the usable lifetime before the request, never at receipt.
    if not isinstance(response, dict) or response.get("token_type") != "Bearer":
        raise GrantRejected("missing or unexpected bearer type")
    lifetime = response.get("expires_in")
    if type(lifetime) is not int:
        raise GrantRejected("missing or non-integer expires_in")
    if lifetime > MAX_LIFETIME:
        raise GrantRejected("expires_in exceeds the one-day reservation limit")
    if lifetime <= 900 or requested + lifetime <= utc() + 900:
        raise GrantRejected("less than the required usable lifetime remains")
    if not isinstance(response.get("access_token"), str) or not re.fullmatch(r"[!-~]{1,8192}", response["access_token"]):
        raise GrantRejected("missing, oversized or malformed bearer value")
    grant = dict(client=identity["client"], principal=identity["principal"], expires=requested + lifetime,
                 token=response["access_token"])
    grant["binding"] = binding(role, tenant, grant)
    validate_grant(role, tenant, grant, minimum=900)
    return grant


def validate_grant(role, tenant, grant, *, minimum=120):
    require(role in AUDIENCES and set(grant) == {"principal", "client", "expires", "token", "binding"}
            and all(isinstance(v, str) and re.fullmatch(GUID, v) for v in (tenant, grant["principal"], grant["client"]))
            and len({tenant, grant["principal"], grant["client"]}) == 3, "Invalid identity")
    now = utc()
    require(type(grant["expires"]) is int and now + minimum < grant["expires"] <= now + MAX_LIFETIME
            and isinstance(grant["token"], str) and re.fullmatch(r"[!-~]{1,8192}", grant["token"])
            and grant["binding"] == binding(role, tenant, grant), "Unusable data-plane grant")


def validate_manifest(manifest, deployment, release="manual", *, minimum=120):
    require(set(manifest) == {"version", "deployment", "subscription", "tenant", "targets", "grants"}
            and manifest["version"] == 3 and manifest["deployment"] == deployment
            and manifest["targets"] == targets(manifest["subscription"], deployment, release)
            and set(manifest["grants"]) == CANDIDATE, "Invalid live manifest")
    for role, grant in manifest["grants"].items():
        validate_grant(role, manifest["tenant"], grant, minimum=minimum)
    for key in ("client", "principal", "token"):
        require(len({g[key] for g in manifest["grants"].values()}) == len(CANDIDATE),
                "Identity reuse across roles")


def environment(role, tenant, endpoints, grant):
    validate_grant(role, tenant, grant)
    prefix = "ROUTE66_LIVE_" + role.upper() + "_"
    fields = {"TOKEN": grant["token"], "EXPIRES": str(grant["expires"]), "PRINCIPAL": grant["principal"],
              "CLIENT_ID": grant["client"], "TENANT_ID": tenant}
    if role == "tables":
        fields.update(ENDPOINT=endpoints["tables_endpoint"])
    else:
        fields.update(NAMESPACE=endpoints["servicebus_namespace"])
    return {prefix + key: value for key, value in fields.items()}
