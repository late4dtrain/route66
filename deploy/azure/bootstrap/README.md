# Reusable identities for live Azure tests

An administrator configures three user-assigned managed identities in a dedicated identity group once. Their names derive from the subscription and role. The disposable group, identity group and CI state group must be separate. GitHub cannot apply this root, change a federation, create a grant or read administrator state. No per-run operator, approval file or extra storage account is required.

## Trust boundary

The [provisioner](../access/README.md) is a separate app restricted to the workload group and the [CI state prefix](../state-access.md). This root assigns three custom roles at the workload group. Keep that group exclusive to Route66. Other resources placed there would inherit the grants. The app and all identities must have distinct principals and clients.

| Role | Allowed access |
|---|---|
| `bus` | The two [Service Bus messaging data operations](https://learn.microsoft.com/en-us/azure/role-based-access-control/permissions/integration#microsoftservicebus) only. Delivery must fail to create a queue. |
| `bus_admin` | Service Bus SDK entity setup. No ARM actions. The Service Bus data-action wildcard excludes generation and revocation of delegation keys. Only the isolated management test on the test VM receives this token. The full delivery suite receives the separate bus token. |
| `tables` | Table read, create, update and delete plus entity operations. No Blob, key, storage account or role administration. |

**Service Bus trial gate.** Microsoft lists no standalone SDK management data operation. [Data Owner](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/integration#azure-service-bus-data-owner) includes wildcard ARM rights and is excluded. The custom data wildcard can include send, receive and future operations. Review the current operation inventory before granting. The exclusions apply to this role only. Confirm the provider accepts them and independently prove entity setup, denial of administration for delivery, denial of key operations and no access to state. A failed trial blocks activation. Do not silently widen access or substitute a built-in owner role.

## Prepare private inputs

1. Review the protected GitHub sources, [federation and preflight](../federation.md), budget, incident owner and reserved empty group. Drain previous deployments and credentials before switching baselines. Never repurpose a per-run state key.
2. Use an independent approved checkout, a clean administrator CLI environment and a directory `$PRIVATE` outside any repository restricted to that user. Disable shell tracing. Use the [Entra CLI backend](versions.tf) with the administrator's own authorised data access. No CI role can substitute for operator access.
3. Create `$PRIVATE/backend.hcl` with the existing CI state `resource_group_name`, `storage_account_name`, private `container_name` and separate key `route66-admin/<subscription-id>/bootstrap.tfstate`. Use a dedicated working directory and the default workspace. No additional container is needed. Confirm the administrator can list, read, write and lease its own prefix and verify [CI denial of administrator keys](../access/README.md#inputs-and-state) before activation. Never store an administrator key below `route66/<subscription-id>/`.
4. Prepare `$PRIVATE/baseline.tfvars.json` with exactly seven fields. Use nonzero lowercase UUID strings for `subscription_id` and `tenant_id`, the approved Azure region in `location`, the three group names in `identity_group`, `test_group`, `ci_state_group`, and an array `approved_subjects`. Start with an empty array.

```sh
set -eu
umask 077
ROOT=deploy/azure/bootstrap
INPUT="$PRIVATE/baseline.tfvars.json"
terraform -chdir="$ROOT" init -reconfigure -input=false -lockfile=readonly -backend-config="$PRIVATE/backend.hcl"
terraform -chdir="$ROOT" plan -input=false -var-file="$INPUT" -out="$PRIVATE/baseline.tfplan"
```

On the first disabled plan expect exactly three identities with no federation or permissions. Review names, tags, tenant, location and every change. Stop on drift, replacement, unapproved scope or unrelated action. Apply the saved plan only after approval with `terraform -chdir="$ROOT" apply "$PRIVATE/baseline.tfplan"`. Verify the new principals have no inherited or unrelated access.

## Approve and verify the baseline

1. Set `approved_subjects` to the reviewed immutable main subject from [federation](../federation.md). Save a fresh plan under a new private filename. Expect three main federations, three custom definitions and three assignments to the corresponding identities. Confirm all IDs and scopes independently before applying the approved plan.
2. Later, when the protected `azure-release` environment and its subject have been verified and approved, add the exact environment subject alongside main. The only new resources should be three additional federations. Removing release should remove only those three. Emptying the array revokes all federations and grants while retaining the three identities.
3. After propagation, verify the baseline with the test group empty. The [audit](../../../build/bootstrap_controller.py) reads the operator's Terraform output and actual Azure resources. It checks the three identities and trusts, exact role definitions and assignments, and rejects unexpected direct assignments visible across the subscription, transitive membership, application roles and delegated grants. Ensure visibility of inherited and child scopes. Separately check directory memberships, privileged eligibility, assignments elsewhere and any other source of access.

```sh
python3 -B build/bootstrap_controller.py audit "$INPUT" --output "$PRIVATE/identities.json"
```

4. The new file contains three entries keyed by the role names above. Each has only `name`, `client` and `principal`. Protect the identifiers. Store the compact JSON as the repository Actions secret `ROUTE66_AZURE_IDENTITIES` after approval. Never print it or place it in an artifact, workflow input, public variable or checkout. Rerun the audit to a new file after changes. Reconcile any rotation before updating the secret.
5. The trusted live job checks group-scoped assignments and definitions again before use. It cannot establish the absence of permissions outside its own view. Run the [approved rehearsal](../terraform/README.md#first-authorised-trial) with positive and negative tests before activation.

## Reuse and recovery

The [reuse guard](../../../plan/phase-9b-standard-github-runners.md#2-make-identity-reuse-safe-before-spending) must block releases while a prior token could still be valid. Only a [verified fresh manual dispatch](../terraform/README.md#live-execution-and-evidence) may overlap earlier manual grants. Never clear or reset the guard to retry. Normal cleanup destroys temporary workloads and verifies absence independently. Standing roles, identities and federations survive.

For exceptional recovery, stop new work, preserve the original records, keep trusted main recovery enabled and resolve every ambiguous resource. After cleanup and expiry, review a plan with no approved subjects to withdraw grants and trust. Verify the exact role assignments and federations are gone before considering deletion of the identities. Keep administrator state private. An interrupted change requires reconciliation from the original state before retry.

## Identity group migration

Use `rg-route66-identities` as the region-independent identity group. Keep the CI group and state account unchanged. Never apply an automatic replacement against the existing group.

1. Disable admission. Confirm expired tokens and clean history. Inventory old principals, federation and grants. Back up administrator state privately.
2. Review the new group and three identities with the administrator. Recreated identities have new principal and client IDs. Approve grants separately.
3. Verify exact subjects and roles, regenerate the audited inventory, update the GitHub secret and verify recovery. Leave release trust separately gated. On failure restore the previous inventory with admission disabled.
4. Retire obsolete SQL and superseded identities only after verifying consumers and access. Verify contents and request separate approval before removing any group.
