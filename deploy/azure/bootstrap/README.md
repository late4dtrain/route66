# Reusable identities for live Azure tests

## Trust boundary

An Azure administrator manages three user-assigned identities directly in a group separate from the workload and state groups. GitHub Actions never creates identities or grants permissions. Use the exact names and permissions in [the read-only audit](../../../.github/scripts/bootstrap_controller.py). Delivery uses `bus`, topology management uses `bus_admin` and Table Storage uses `tables`. ACI has no identity.

The setup role needs [Service Bus management actions](https://learn.microsoft.com/en-us/azure/role-based-access-control/permissions/integration#microsoftservicebus) in addition to its data permissions. Allow namespace read and read/write for queues, topics, subscriptions and subscription rules. The namespace is removed by the provisioning identity, so setup needs no delete, namespace write, authorisation rule or key permissions. Keep delivery limited to sending and receiving messages.

For an existing setup role, inspect its assignment and definition first. Replace only its empty Actions list with the nine actions in `PERMISSIONS["bus_admin"]`. Verify the updated definition before enabling a run. The workflow rejects either missing or extra rights. A successful namespace read alone does not prove that queue creation is authorised.

## Prepare private inputs

1. For each role use `identity_name(subscription, role)` and tags `project=route66`, `purpose=live-tests` and `role=<role>`. Set up only the approved federated credentials defined by `SUBJECTS`, using the [GitHub issuer and audience](../federation.md). Main and release require separate approval.
2. Use Azure RBAC directly with the exact `PERMISSIONS` and empty NotActions. Use only the workload group as assignment and assignable scope. Use the Azure management API for deterministic definition and assignment GUIDs from `role_id(scope, role)` and `role_id(scope, role, principal)`. Verify existing objects before making changes.
3. Prepare a private JSON file outside the checkout with `subscription_id`, `tenant_id`, `location` (identity region), `test_group`, `identity_group`, `ci_state_group`, `approved_subjects` (array) and `identities` (object keyed by role with approved `name`, `principal` and `client` values). Use lowercase GUIDs. Verify these values independently against the approved provisioning record.

## Approve and verify the baseline

With the workload group empty, sign in as an independent administrator using Azure CLI. Run `python -B .github/scripts/bootstrap_controller.py audit <private-input.json> --output <new-private-inventory.json>`. The audit reads ARM and Microsoft Graph. Review inherited grants separately. Store only the verified inventory in the GitHub secret `ROUTE66_AZURE_IDENTITIES`. No Terraform output or administrator state file is needed.

## Reuse and recovery

Keep recovery available until [teardown](../terraform/README.md) is verified. Stop new runs before revocation. After cleanup and token expiry withdraw the exact role assignments and federations directly and verify removal.

## Identity group migration

Use `rg-route66-identities` as the region-independent identity group. Keep the CI group and state account unchanged. Never apply an automatic replacement against the existing group.

1. Disable admission. Confirm expired tokens and clean history. Inventory old principals, federation and grants. Keep the approved inventory private.
2. Review the new group and three identities with the administrator. Recreated identities have new principal and client IDs. Approve grants separately.
3. Verify exact subjects and roles, regenerate the audited inventory, update the GitHub secret and verify recovery. Leave release trust separately gated. On failure restore the previous inventory with admission disabled.
4. Retire obsolete SQL and superseded identities only after verifying consumers and access. Verify contents and request separate approval before removing any group.
