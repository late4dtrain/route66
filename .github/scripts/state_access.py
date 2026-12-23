"""Prepare a private review file for the shared CI backend. No Azure client or grant operation."""

import argparse
import json
import os
import re
import sys
import uuid
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
CONTAINERS = "Microsoft.Storage/storageAccounts/blobServices/containers"
BLOBS = CONTAINERS + "/blobs"


def condition(container, prefix):
    # Blob.List shares blobs/read with ordinary reads but has no resource path.
    # All three guards are required even though there are only two data actions.
    read = f"ActionMatches{{'{BLOBS}/read'}}"
    write = f"ActionMatches{{'{BLOBS}/write'}}"
    listing = "SubOperationMatches{'Blob.List'}"
    path = f"@Resource[{BLOBS}:path]"
    request = f"@Request[{BLOBS}:prefix]"
    guards = [(f"{read} AND NOT {listing}", path), (f"{read} AND {listing}", request), (write, path)]
    return "\nAND\n".join(f"""(
  !({action}) OR (
    @Resource[Microsoft.Storage/storageAccounts:isHnsEnabled] BoolEquals false
    AND @Resource[{CONTAINERS}:name] StringEquals '{container}'
    AND {attribute} StringStartsWith '{prefix}'
  )
)""" for action, attribute in guards)


def review(*, subscription_id, principal_id, resource_group, storage_account, container):
    for value in (subscription_id, principal_id):
        parsed = uuid.UUID(value) if isinstance(value, str) else None
        if not parsed or str(parsed) != value or not parsed.int:
            raise ValueError("Expected a nonzero lowercase UUID")
    if (subscription_id == principal_id or not re.fullmatch(r"[-a-zA-Z0-9_().]{1,90}", resource_group)
            or resource_group.endswith(".") or not re.fullmatch("[a-z0-9]{3,24}", storage_account)
            or not re.fullmatch("[a-z0-9][a-z0-9-]{1,61}[a-z0-9]", container) or "--" in container):
        raise ValueError("Invalid backend or identity")

    subscription = "/subscriptions/" + subscription_id
    scope = (f"{subscription}/resourceGroups/{resource_group}/providers/Microsoft.Storage/storageAccounts/"
             f"{storage_account}/blobServices/default/containers/{container}")
    prefix = f"route66/{subscription_id}/"
    # Reuse a single custom definition for independently approved provisioning principals.
    role = uuid.uuid5(uuid.NAMESPACE_URL, "route66/state/" + scope.lower())
    assignment = uuid.uuid5(uuid.NAMESPACE_URL, f"route66/state/{role}/{principal_id}")
    role_id = f"{subscription}/providers/Microsoft.Authorization/roleDefinitions/{role}"
    assignment_id = f"{scope}/providers/Microsoft.Authorization/roleAssignments/{assignment}"
    permissions = dict(actions=[], notActions=[], notDataActions=[],
                       dataActions=[BLOBS + "/read", BLOBS + "/write"])
    definition = dict(roleName=f"Route66 CI state {role}", assignableScopes=[scope], permissions=[permissions],
                      description="State and run records. Requires the reviewed container and prefix condition.")
    grant = dict(roleDefinitionId=role_id, principalId=principal_id, principalType="ServicePrincipal",
                 conditionVersion="2.0", condition=condition(container, prefix))
    return dict(prefix=prefix, roleDefinition=dict(id=role_id, body=dict(properties=definition)),
                roleAssignment=dict(id=assignment_id, body=dict(properties=grant)))


def review_bytes(**settings):
    # Keep the operator's review and the hosted comparison byte-identical across platforms.
    return (json.dumps(review(**settings), indent=2) + "\n").encode("utf-8")


def private_path(path):
    if not path.is_absolute() or path.drive.startswith("\\\\") or ":" in path.name or path.is_symlink():
        raise ValueError("Choose an absolute local file")
    directory = path.parent.resolve(strict=True)
    if directory.is_relative_to(ROOT) or any((p / ".git").exists() for p in (directory, *directory.parents)):
        raise ValueError("Use a directory outside version control")
    if os.name == "posix" and (directory.stat().st_mode & 0o077 or directory.stat().st_uid != os.getuid()):
        raise ValueError("An operator-only directory is required")
    return directory / path.name


def unique_fields(pairs):
    data = dict(pairs)
    if len(data) != len(pairs):
        raise ValueError("Duplicate settings")
    return data


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--prepare-review", action="store_true", required=True)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        if any(name in os.environ for name in ("GITHUB_ACTIONS", "ACTIONS_ID_TOKEN_REQUEST_URL")):
            raise ValueError("Operator workstation required")
        source, destination = private_path(args.input), private_path(args.output)
        if not source.is_file() or source.stat().st_size > 4096:
            raise ValueError("Invalid settings file")
        settings = json.loads(source.read_text(encoding="utf-8"), object_pairs_hook=unique_fields)
        body = review_bytes(**settings)
        with open(destination, "xb", opener=lambda name, flags: os.open(name, flags, 0o600)) as file:
            file.write(body)
    except (OSError, ValueError, TypeError, RecursionError):
        sys.exit("No approval. Check the private inputs, operator context and unused output path.")
    print("Private review prepared. No Azure changes were made.")


if __name__ == "__main__":
    main()
