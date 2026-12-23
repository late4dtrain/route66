# Provisioning access for Route66 live tests

An independent operator runs this root from a reviewed, pinned checkout. Never use the candidate checkout or GitHub Actions for a real plan or apply. Use [the offline tests](tests/scope.tftest.hcl) for CI. No grant is enabled by default. Require explicit authorisation for each federation, permission, network change and paid test.

## Scope and prerequisites

Use an interactive Azure CLI user in the approved directory and subscription with narrowly scoped role definition and assignment administration. Keep these permissions and the operator's session outside GitHub. Reserve a private directory outside the checkout as `PRIVATE`. Use a clean environment without credential overrides, automatic variable files or shared plugin directories. Keep all plans, state and command output private.

Prepare `$PRIVATE/access.tfvars.json` with the following string fields. Keep the activation flags out of this file.

| Fields | Required values |
|---|---|
| `subscription_id`, `tenant_id` | Lowercase UUIDs for the shared subscription and its directory |
| `owner_id`, `repository_id` | Numeric strings independently checked against the public `late4dtrain/route66` repository, the [pinned GitHub IDs](../../../build/azure_scope.py) and the [immutable subject preflight](../../../.github/workflows/azure-preflight.yml) |
| `trusted_ref` | `refs/heads/main` or one separately reviewed exact version tag such as `refs/tags/v1.0.0-pre.1` |
| `main_client_id`, `main_principal_id` | Existing single-tenant `route66-github-azure-ci` application ID and its enterprise application's service principal object ID, both lowercase UUIDs |
| `release_client_id`, `release_principal_id` | Separate `route66-github-azure-release` IDs, required for a tag. Omit both when preparing main without the release app. |
| `test_group`, `identity_group` | Existing empty disposable group and separate [bootstrap](../bootstrap/README.md) identity group |
| `attestation_group`, `attestation_account`, `attestation_container` | Dedicated operator storage group, account and shared attestations container |
| `operator_state_container` | Private container in that operator account for approvals and state |
| `ci_state_group`, `ci_state_account` | Existing CI backend group and account used solely for collision checks |

Verify real scopes and names independently. A wrong private input can point at the wrong resources. Use a private AzureRM backend file `$PRIVATE/access.hcl` with `resource_group_name`, `storage_account_name` and `container_name` pointing to the **operator state** container above. Choose a separate `key` of `route66/<subscription-id>/access/main.tfstate` or `route66/<subscription-id>/access/<exact-version-tag>.tfstate`. Use the default workspace and a separate working directory per key. Preserve the original key and lock for recovery. The [backend](versions.tf) uses Entra Blob authentication. Never supply a key credential, SAS or CI backend configuration.

## Review trust before granting access

From the repository root use Terraform 1.16.6 with the committed AzureRM 5.10.0 lock, Python 3.11+, GitHub CLI and Azure CLI. Keep app management outside this Terraform root. For an app with no federated credential, complete the [new credential procedure](../federation.md#new-credential-only) first. For an existing `route66-main` trust, leave the credential intact and use the following read-only check before the first Azure role assignment, including any CI backend grant.

```sh
set -eu
umask 077
ROOT=deploy/azure/access
INPUT="$PRIVATE/access.tfvars.json"
python3 -B build/entra_federation.py audit-before-grants "$INPUT"
```

This checks the registered application, service principal, public repository identity and sole approved credential. It requires zero visible Azure role assignments in the selected subscription, including child and inherited scopes. Independently verify privileged eligibility, directory roles, group memberships and access across subscriptions and management groups. Stop on unexpected access or incomplete visibility. Keep the proof app unchanged.

Compare the exact [GitHub subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) with the reviewed preflight and private credential specification. The issuer is `https://token.actions.githubusercontent.com`, the audience is `api://AzureADTokenExchange` and the subject is `repo:late4dtrain@<owner-id>/route66@<repository-id>:ref:<trusted-ref>`. Review all workflows and write paths that can request tokens on this ref. Keep access disabled if they cannot be secured.

Only after separate authorisation for the operator backend, initialize the new key and inspect the disabled plan.

```sh
terraform -chdir="$ROOT" init -reconfigure -input=false -lockfile=readonly -backend-config="$PRIVATE/access.hcl"
terraform -chdir="$ROOT" plan -input=false -var-file="$INPUT"
```

Require zero managed resources on first use. On an existing key, applying a plan without activation inputs **revokes** existing grants. Stop on unexpected state. If separately approved roles already exist, recheck federation with `python3 -B build/entra_federation.py audit-trust "$INPUT"` and compare every actual assignment with the approved inventory. That mode skips Azure RBAC and cannot replace the initial check.

## Grant, prove and revoke

After explicit approval create a separate private `$PRIVATE/enable.tfvars.json` containing only `enable_nonproduction_grants` set to Boolean `true` and `approved_subject` set to the exact verified subject. Generate a private plan.

```sh
terraform -chdir="$ROOT" plan -input=false -var-file="$INPUT" \
  -var-file="$PRIVATE/enable.tfvars.json" -out="$PRIVATE/grants.tfplan"
```

Require exactly two [custom roles](https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles) and two assignments to the reviewed service principal. Compare the [fixed permissions](main.tf) with the actual plan and the registered [SQL operations](https://learn.microsoft.com/en-us/azure/role-based-access-control/permissions/databases#microsoftsql). Reject replacements, wildcard actions and every unreviewed scope or change. Use only `terraform -chdir="$ROOT" apply "$PRIVATE/grants.tfplan"` after final approval. Never target individual resources.

1. The provisioning assignment covers only the disposable group. SQL administrator, firewall and Entra-only settings are powerful. The pinned [server](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/internal/services/mssql/mssql_server_resource.go) and [database](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/internal/services/mssql/mssql_database_resource.go) implementations also manage server policies and read database configuration. The group must remain dedicated. RBAC cannot constrain all names, SKUs and settings inside it. Require the checked disposable plan, policy controls and independent verification.
2. The attestation assignment is scoped to one container. Its [Blob condition](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac-examples) restricts reads to `route66/<subscription-id>/active.json` and `records/ci-*.json` under the same prefix. Store only operator attestations there. Test allowed reads, denied listing and denied access to neighbouring fixtures, private records and writes. Verify the provisioner cannot grant roles, modify groups or identities, list service keys or access other resources. Verify actual effective access after propagation. The shared CI backend requires its own approval and conditioned access outside this root.

Keep live switches off until the [live runbook](../terraform/README.md#first-authorised-trial) prerequisites are met. Offline mocks cannot establish effective permissions. Investigate denied calls against the activity log before considering any change. [PR and main checks](../terraform/README.md#pr-execution-and-the-merge-check) run without Azure. Every prerelease and stable release needs a fresh live run and confirmed teardown.

To retire a trust, stop new submissions, finish verified cleanup and drain token issuance. The directory operator removes the exact federation. Using the original state and input, save a fresh plan **without** the enable file. Review deletion of only these assignments and definitions, then apply the saved plan. Revoke separate backend access through its owner. Verify no residual access after propagation and token expiry. Repeat for every tag immediately after use. Preserve the private state and approval evidence. On partial failure, keep activation blocked and reconcile the actual IDs against the saved plan and original state before retrying.
