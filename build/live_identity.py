"""Validate a short-lived, run-specific data-plane grant. No ambient Azure credential chain."""

import base64
import json
import re

from azure_plan import resource_names
from azure_scope import DEPLOYMENT, GUID, require, utc


AUDIENCES = {
    "bus": "https://servicebus.azure.net",
    "bus_admin": "https://servicebus.azure.net",
    "tables": "https://storage.azure.com",
    "sql_schema": "https://database.windows.net",
    "sql_setup": "https://database.windows.net",
    "sql_runtime": "https://database.windows.net",
}
CANDIDATE = frozenset({"bus_admin", "bus", "tables", "sql_schema"})


def targets(subscription, deployment, release="manual"):
    require(re.fullmatch(GUID, subscription) and re.fullmatch(DEPLOYMENT, deployment), "Invalid target")
    namespace, storage, server = resource_names(subscription.lower(), deployment, release)
    return {
        "servicebus_namespace": f"{namespace}.servicebus.windows.net",
        "tables_endpoint": f"https://{storage}.table.core.windows.net",
        "sql_server": f"{server}.database.windows.net",
        "sql_database": "route66_tests",
    }


def claims(token):
    # Defense in depth for tokens from the direct TLS exchange. Only Entra and
    # the target service authenticate these tokens. Never log or forward claims.
    require(isinstance(token, str) and len(token) <= 8192 and
            re.fullmatch(r"[\w-]+\.[\w-]+\.[\w-]+", token, flags=re.ASCII), "Invalid token")
    data = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(data + "=" * (-len(data) % 4)))


def validate_grant(role, tenant, grant, *, minimum=120):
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


def validate_manifest(manifest, deployment, release="manual", *, minimum=120):
    require(set(manifest) == {"version", "deployment", "subscription", "tenant", "targets", "grants"}
            and manifest["version"] == 2 and manifest["deployment"] == deployment
            and manifest["targets"] == targets(manifest["subscription"], deployment, release)
            and set(manifest["grants"]) == CANDIDATE, "Invalid live manifest")
    for role, grant in manifest["grants"].items():
        validate_grant(role, manifest["tenant"], grant, minimum=minimum)
    for key in ("client", "principal"):
        require(len({g[key] for g in manifest["grants"].values()}) == len(CANDIDATE),
                "Identity reuse across roles")


def environment(role, tenant, endpoints, grant):
    validate_grant(role, tenant, grant)
    prefix = "ROUTE66_LIVE_" + ("SQL" if role.startswith("sql_") else role.upper()) + "_"
    fields = {"TOKEN": grant["token"], "EXPIRES": str(grant["expires"]), "PRINCIPAL": grant["principal"],
              "CLIENT_ID": grant["client"], "TENANT_ID": tenant}
    if role.startswith("sql_"):
        fields.update(SERVER=endpoints["sql_server"], DATABASE=endpoints["sql_database"])
    elif role == "tables":
        fields.update(ENDPOINT=endpoints["tables_endpoint"])
    else:
        fields.update(NAMESPACE=endpoints["servicebus_namespace"])
    return {prefix + key: value for key, value in fields.items()}
