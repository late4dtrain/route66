# Provisioning access for live tests

An Azure administrator manages this root once for each approved provisioning application. The GitHub workflow can only use the resulting scoped permissions. It cannot grant access. Review [the GitHub prerequisites](../readiness.md) and [the threat model](../../../plan/phase-9b-standard-github-runners.md) before enabling access. The test group must be empty and permanently reserved for Route66 tests.

## Inputs and state

Use an independent, reviewed checkout on an administrator workstation, an Azure CLI user in the approved subscription and a private directory outside Git. Disable shell tracing and credential overrides. Keep plans and identifiers private. Run [offline tests](tests/scope.tftest.hcl) in CI. Never apply this root from GitHub or a PR checkout.

Prepare `$PRIVATE/access.tfvars.json` with these string fields. Use separate private directories and state keys for main and release.

| Fields | Required values |
|---|---|
| `subscription_id`, `tenant_id` | Lowercase, nonzero UUIDs for the shared subscription and directory |
| `owner_id`, `repository_id` | Independently verified immutable GitHub IDs `52351969` and `889549186` |
| `trusted_ref` | `refs/heads/main` or `environment:azure-release` |
| `main_client_id`, `main_principal_id` | Application client ID and enterprise application object ID of the dedicated main app |
| `release_client_id`, `release_principal_id` | Unique IDs for the release app. Required for release. Omit both for main when the release app has not been created. |
| `test_group`, `identity_group`, `ci_state_group` | Three distinct existing groups for workloads, managed identities and state respectively |

In `$PRIVATE/access.hcl` set `resource_group_name`, `storage_account_name` and `container_name` to the **existing private CI state container**. Select `route66-admin/<subscription-id>/access-main.tfstate` or `route66-admin/<subscription-id>/access-release.tfstate` as the `key`. Keep all administrator keys outside the CI prefix `route66/<subscription-id>/`. Use the default workspace and the [Entra CLI backend](versions.tf) with the administrator's own authorised login. No additional group, storage account or container is required. Never initialise from a workflow or pass credentials through backend files.

**Check isolation first.** A private container alone does not separate administrators and CI. Verify all existing data grants, group memberships, account key access and shared access signatures. Anyone with wider container rights could read or change administrator state. Confirm the operator can perform the required reads, writes, prefix lists and leases, and explicitly test that both CI apps are denied reads, lists, writes and leases under `route66-admin/` before activation. Use disposable fixtures under that prefix for negative testing. Never test writes against actual state. Stop if any client needs broader permissions, can list the container root or can reach the other prefix.

## Inspect and enable the baseline

1. Independently verify the selected GitHub environment rules and [federation](../federation.md). Inspect the service principal's directory roles, privileged eligibility, group membership, inherited roles and grants across subscriptions and management groups. Keep activation off on unexpected or incomplete evidence.
2. For a new app with its verified trust and no roles yet, check the empty baseline before granting anything.

```sh
set -eu
umask 077
ROOT=deploy/azure/access
INPUT="$PRIVATE/access.tfvars.json"
python3 -B build/entra_federation.py audit-before-grants "$INPUT"
terraform -chdir="$ROOT" init -reconfigure -input=false -lockfile=readonly -backend-config="$PRIVATE/access.hcl"
terraform -chdir="$ROOT" plan -input=false -var-file="$INPUT"
```

3. Expect zero managed resources on the first disabled plan. Applying a disabled plan on an existing enabled key **revokes** that access. For an already enabled app, use `audit-trust` and independently reconcile all effective grants.
4. After one-time approval, create `$PRIVATE/enable.tfvars.json` with Boolean `enable_nonproduction_grants` set to `true` and `approved_subject` equal to the exact observed immutable subject. Prepare and review the plan.

```sh
terraform -chdir="$ROOT" plan -input=false -var-file="$INPUT" \
  -var-file="$PRIVATE/enable.tfvars.json" -out="$PRIVATE/grants.tfplan"
```

5. Require one custom role and one assignment to the selected provisioner at the exact test group. Compare every permission with [main.tf](main.tf). The only authorisation operations read role assignments and definitions for the live identity audit. The app manages ACI groups, Service Bus namespaces and storage accounts. It can request user delegation keys and read, write and delete blobs throughout the dedicated workload group. Never include the shared backend or unrelated resources. ACI itself receives no Azure role. Those rights cannot enforce individual SKUs or names. Rely on a dedicated empty group, policy controls, spending limits and a checked saved plan. Reject grants outside the group, role or identity writes, key listing, wildcard actions, additional data permissions, replacements and unrelated changes.
6. Only after approval apply the saved plan with `terraform -chdir="$ROOT" apply "$PRIVATE/grants.tfplan"`. Independently verify the assignment and rejected out-of-scope calls. Grant [conditioned CI state access](../state-access.md) separately for this principal. Verify access to the reuse records under the same approved prefix and denial of delete and neighbouring paths. Never grant a provisioner access to administrator records.
7. Complete the [reusable managed identity setup](../bootstrap/README.md). Confirm the main app can also recover an interrupted release using the original state. Admit an approved [live rehearsal](../terraform/README.md#first-authorised-trial) before enabling releases. No interactive step is part of a normal run.

## Revocation

Disable submissions first and keep main recovery available. Reconcile the original state and Azure resources, verify cleanup and wait for issued credentials to expire. Remove the exact federation and backend grant separately. Use the original inputs and key to save a disabled plan without the enable file. Review deletion of only the intended assignment and definition before applying. Verify revocation after propagation. Preserve state and reconcile incomplete changes by exact IDs before retrying.
