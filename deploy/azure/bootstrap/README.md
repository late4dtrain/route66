# Independent administrator control for live tests

This [Terraform root](main.tf) owns six user-assigned managed identities for one deployment, their exact GitHub federations and four data-role assignments. The [operator helper](../../../build/bootstrap_controller.py) verifies and records the operator's decisions. It never applies Terraform or changes an Azure role. Keep all live switches disabled until an approved trial proves this procedure, failure recovery and billing limits.

## Trust boundary

Use an independently reviewed, pinned checkout on an administrator-controlled machine. Use an interactive Azure CLI user in the approved tenant and subscription. Keep that user's login, Terraform state, grant authority and access to private records outside Route66 Actions and the disposable group. Never run the helper or this root in a PR checkout. Never federate the operator to a Route66 subject.

- Use an existing dedicated identity group separate from the test and state groups. The routine provisioner must have no grant authority, identity administration or operator storage write access.
- Confirm the operator can read role assignments throughout the selected subscription. Keep this access with the operator. Independently check group membership, grants outside the subscription and permissions outside Azure RBAC. The helper can verify only the assignments visible to its caller for each principal.
- Use a separate private storage account for administrative records. Put state and approvals in one container. Put only the read-only attestations needed by [the trusted workflow](../../../build/azure_access.py) in another. Use Entra Blob authentication, versioning and restricted network access. Grant the trusted workflow only read access to the attestation paths it needs. Grant the candidate no access to either container.
- Verify the immutable repository and owner IDs, the exact issuer, audience and subject from the reviewed preflight, and the source of the request independently. Confirm the exact main or release tag ref and candidate SHA. A tag needs separate authorization. An exact subject identifies a ref, so all workflows with permission to obtain an assertion on that ref need review. Keep activation blocked when those write paths cannot be controlled.
- Confirm spending permission, location, approved fixed setup and test egress, owner, expiry and an independent recovery operator before starting. Register required resource providers through the administrator process. Confirm no old job, token exchange or Terraform operation is still running.

## Prepare private inputs

Set `AZURE_BOOTSTRAP_ACCOUNT`, `AZURE_BOOTSTRAP_CONTAINER` (shared attestations), `BOOTSTRAP_STATE_CONTAINER` (operator only), `AZURE_SQL_SETUP_IPV4` and `AZURE_SQL_TEST_IPV4` in the operator environment. The attestation and operator containers must differ. Use a private directory outside the checkout with read access restricted to the administrator. The examples assume a POSIX shell at the repository root and `PRIVATE` pointing to that directory.

Create `$PRIVATE/approval.tfvars.json` with these **string** fields only. The helper derives every identity, scope, role, issuer, audience and federation name. Do not include secrets, grant IDs, tokens, a caller-selected scope or `enable_grants`.

| Fields | Required values |
|---|---|
| `subscription_id`, `tenant_id` | Independently approved lowercase UUIDs |
| `identity_group`, `test_group`, `location` | The separate identity and test groups and approved Azure region |
| `owner_id`, `repository_id` | Exactly `"52351969"` and `"889549186"`, the verified immutable GitHub IDs for late4dtrain and Route66 |
| `trusted_ref` | `refs/heads/main` or one explicitly approved `refs/tags/v…` |
| `candidate`, `deployment` | Exact 40-character candidate SHA and `ci-<run-id>-<original-attempt>` |

Create `$PRIVATE/backend.hcl` for the AzureRM backend using the operator's own resource group, `storage_account_name` and private `container_name`. Set `use_azuread_auth = true`, use the administrator's Azure CLI session and set `key` to `route66/<lowercase-subscription-id>/<deployment>.tfstate`. Use a new key for every deployment and never reuse a key on another run. Keep the same key during recovery. Do not use a non-default Terraform workspace, ambient credential overrides, shared plugin directories or unreviewed `.auto.tfvars` files.

## Issue and attest access

Only proceed to each apply after reviewing the saved plan. Stop on replacements, unrelated resources, new providers, unexpected actions, ambiguous ownership or scope differences. Preserve the private plans and records on failure. The workflow waits only a bounded time for each attestation. Arrange the operator handoffs before starting. A timeout requires recovery rather than widening permissions or extending an expired approval.

### 1. Reserve and prepare

Run `reserve` **before Terraform initialization** so the new state blob must still be absent. It checks the expected identity and role-assignment IDs in Azure, records the intended principals, targets, grants and federations under `approvals/<deployment>.json` and conditionally reserves `active.json`. All paths in both containers begin with `route66/<lowercase-subscription-id>/`.

```sh
umask 077
ROOT=deploy/azure/bootstrap
INPUT="$PRIVATE/approval.tfvars.json"
python3 -B build/bootstrap_controller.py reserve "$INPUT"
terraform -chdir="$ROOT" init -reconfigure -lockfile=readonly -backend-config="$PRIVATE/backend.hcl"
terraform -chdir="$ROOT" plan -var-file="$INPUT" -out="$PRIVATE/prepare.tfplan"
```

The plan must create only the six named identities with the deployment and revision tags. At this point there are no assignments or federations. After approval, apply and attest.

```sh
terraform -chdir="$ROOT" apply "$PRIVATE/prepare.tfplan"
python3 -B build/bootstrap_controller.py prepared "$INPUT"
```

The helper compares the private backend output, `terraform output -json attestation` and independent ARM observations. It records the state lineage and actual principal and client IDs privately and writes `prepared` to the shared current record. The trusted provisioner can now configure the separate SQL setup identity as the Entra administrator on the disposable server. This identity never reaches the candidate.

Before publishing `prepared` and before authorizing grants, the helper queries ARM at subscription scope for each of the six principal IDs. All six lists must be empty. At activation they must match the four assignments below exactly, including their scopes, principal IDs and role definitions. A failed, malformed or paginated response blocks the handoff. Investigate unexpected access before retrying.

### 2. Verify the disposable targets and grant access

Wait for the trusted deployment to create its exact namespace, account, SQL server, database and reviewed firewall rules. Confirm the deployment has not been superseded. `authorize` checks ownership, revision, egress, expiry, service settings and the SQL administrator independently using ARM.

```sh
python3 -B build/bootstrap_controller.py authorize "$INPUT"
terraform -chdir="$ROOT" plan -var-file="$INPUT" -var=enable_grants=true -out="$PRIVATE/grant.tfplan"
```

Review all six federations and the following fixed assignments against the original approval. Compare role IDs with the Azure built-in [Service Bus roles](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/integration#azure-service-bus-data-owner) and [Table role](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/storage#storage-table-data-contributor).

| Identity | Permission and boundary |
|---|---|
| `bus` | Separate Azure Service Bus Data Sender and Data Receiver assignments on the temporary namespace |
| `bus_admin` | Azure Service Bus Data Owner on that namespace, used only for the isolated management checks |
| `tables` | Storage Table Data Contributor on the temporary storage account |
| `sql_setup`, `sql_runtime`, `sql_schema` | No ARM data role. The trusted SQL setup tool manages scoped contained database users and verifies the runtime and schema checks separately. |

After approval, apply. Require the shared record still matches the same deployment. The helper verifies the grants, actual federations and unchanged identity IDs against the prior private approval before exposing the active attestation.

```sh
terraform -chdir="$ROOT" apply "$PRIVATE/grant.tfplan"
python3 -B build/bootstrap_controller.py active "$INPUT"
```

If Azure reads lag, inspect the approved scope and retry the attestation only. Never issue a substitute identity. No access token, secret, signing key, Terraform output file or state blob is copied to the shared container.

## Revoke and recover

When testing ends or a job fails, stop further token issuance and coordinate with the cleanup operator. Use the original private inputs, reviewed checkout, backend and state lineage. For partial provisioning, compare every state entry and actual ARM ID with the private approval. Reconcile interrupted operations before planning removal. Never import or delete by prefix, move a state key, force-unlock a lease or remove an entire group.

```sh
terraform -chdir="$ROOT" plan -destroy -var-file="$INPUT" -var=enable_grants=true -out="$PRIVATE/remove.tfplan"
```

Review the removal plan against the exact identities, federations and role IDs. It must remove only the resources owned by this deployment. Stop on unrecorded resources or outstanding operations. After explicit approval, remove and verify.

```sh
terraform -chdir="$ROOT" apply "$PRIVATE/remove.tfplan"
python3 -B build/bootstrap_controller.py clean "$INPUT"
```

The helper requires empty operator state and checks the actual identities and all expected role IDs independently. A missing parent identity also removes its child federation. A reservation interrupted before any state was created can be closed only after those checks. The helper conditionally writes `records/<deployment>.json` followed by `active.json` with verified absence and empty identities and grants. A conflict, active lease or unexpected response blocks completion. A failed final write can be retried with the original approval after investigating the failure.

Preserve the private `prepared/<deployment>.json` checkpoint. Once identities have been recorded, cleanup uses those principal IDs to verify the assignment lists are empty even after identity deletion. For a partial apply interrupted before this checkpoint, record any created principal IDs privately and check their assignments independently before and after removal. Escalate any unexpected assignment to the subscription administrator before changing it.

Revocation cannot recall a token already received by a test. Ensure the independent [resource cleanup](../terraform/README.md) also completes and removes the database, server and other temporary targets. Confirm absence and that prior-run tokens cannot access later targets. Review retained records, alert on orphans and block new spending until both cleanup records reconcile.
