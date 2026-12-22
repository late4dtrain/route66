# Temporary Azure test infrastructure

The [Phase 9B plan](../../../plan/phase-9b-temporary-azure-pr-tests.md) covers a full Release run against **Azure Service Bus Standard** and **Azure Tables in a Standard LRS StorageV2 account**. These resources incur charges until deletion. The authorization rule supports the entity management exercised by the transport tests. Both services contain synthetic data only.

**New deployments default to off.** No role, identity, state blob or Azure resource is created by merging the workflows. A successful live run requires provisioning, the complete suite, removal of handoff artifacts and confirmed teardown. Keep the [component lane](../../../.github/workflows/component-tests.yml) available to all PRs.

## State and prerequisites

1. Finish any previous group-owning deployments with their original root, state and lock before switching. Never point this root at legacy state.
2. Have an administrator pre-register `Microsoft.ServiceBus` and `Microsoft.Storage`. Reserve one empty, dedicated group in the approved subscription and region. This root only reads the group. Separate it from the existing state group, account and private container. Check provider quotas, network access and applicable policies. CI requires public Azure endpoints reachable from fresh GitHub-hosted Ubuntu runners.
3. Define an owner, weekly budget alert and escalation route. Enable workflow failure notifications for the owner and monitor the age of the active record independently. Verify the alert reaches someone able to recover the deployment. Azure billing, retained state versions and GitHub runner charges can continue after a failed run.
4. Use a separate single-tenant CI identity with GitHub [OIDC federation](https://learn.microsoft.com/azure/developer/github/connect-from-azure-openid-connect). Leave the sign-in proof app without roles. Confirm the actual issuer, audience, repository IDs and exact trusted main subject from a controlled sign-in before granting permissions. Keep tokens private. Never trust a generic PR subject. Use a separate release identity and verify its exact trusted tag subject before any future release. Protect main, tag creation and workflow changes, including every workflow that can mint a token on a trusted ref.
5. Limit the management role to the **test group**. Validate the following permissions during both provisioning and teardown in an authorised trial. Exclude group changes, provider registration, role assignments and access to other groups and backend keys. Do not grant subscription Contributor or Owner. Stop if the provider needs a broader role than approved.
   - Allow group and resource-list reads. Allow read, write and delete for the Service Bus namespace, its authorization rules and the test storage account. Allow listing keys for the rules and test account.
   - AzureRM 5.10.0 reads the [Service Bus network rules](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/internal/services/servicebus/servicebus_namespace_resource.go#L550-L553) during refresh. Include `Microsoft.ServiceBus/namespaces/networkrulesets/read`.
   - For [storage service properties and migration status](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/internal/services/storage/storage_account_resource.go#L2157-L2186), include `Microsoft.Storage/storageAccounts/blobServices/read`, `Microsoft.Storage/storageAccounts/fileServices/read` and `Microsoft.Storage/storageAccounts/accountMigrations/read`.
6. Give the identity Entra Blob data-plane access only at the existing container, with [Azure role conditions](https://learn.microsoft.com/azure/storage/blobs/storage-auth-abac-examples) restricting both blob paths and list prefixes to the approved Route66 path. Review inherited access. Verify read, create, write, metadata, lease and permitted deletion using disposable fixtures. Test denied reads, writes, listings and leases outside the prefix with operator-owned dummy blobs. Verify Terraform 1.16.6 [AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm) behaviour with these conditions. If it needs a broader list or other permissions, keep provisioning disabled and agree a dedicated container first.

Only the operator's private setup record contains the actual backend coordinates. The backend uses OIDC and Entra data-plane authentication. Key and metadata paths inside the existing container are

| Path under `route66/<lowercase-subscription-id>/` | Purpose |
|---|---|
| `ci-<run-id>-<original-attempt>.tfstate` | One new Terraform state blob per deployment. Terraform creates it. No empty upload or state migration. |
| `records/active.json` | Single active deployment. Conditional writes prevent races. Holds original run and PR evidence, target fingerprint, deterministic IDs, phase, lineage and two-hour expiry. |
| `records/ci-<run-id>-<original-attempt>.json` | Completed record created only after Terraform and Azure agree that resources are absent. |

Use only the default workspace. State and saved plans can contain credentials. Never publish their contents, debug logs or raw test reports. Retain failed state for recovery. Review versioning, soft-deleted data and the retention of empty state and completed records with the backend owner. Do not change retention for other projects.

## GitHub Actions setup

Configure the following **Actions secrets** privately. Replace the old backend variables in a coordinated change. These workflows use no deployment environment for Azure. A private repository may lack environment protections. Restrict write access to trusted maintainers, including everyone who can edit same-repository workflows or push commits to eligible branches. Repository secrets are visible to workflows that reference them. If these controls are inadequate, keep automatic testing disabled and use a separately controlled dispatcher.

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | Dedicated main identity and approved target |
| `AZURE_TEST_RESOURCE_GROUP` | Existing empty group reserved for the test lane |
| `TERRAFORM_STATE_RESOURCE_GROUP_NAME`, `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME`, `TERRAFORM_STATE_CONTAINER_NAME` | Existing, independently managed state backend |
| `AZURE_RELEASE_CLIENT_ID` | Separately trusted identity for an eventual release, scoped to the same target |

Set these **repository variables** only after the corresponding controls are in place.

| Variable | Meaning |
|---|---|
| `ROUTE66_AZURE_LOCATION` | Approved group location, default `westeurope` |
| `ROUTE66_AZURE_MAINTAINERS` | Comma-separated GitHub logins. Limit push permissions separately. An event actor alone cannot establish who wrote every commit. |
| `ROUTE66_AZURE_RECOVERY_ENABLED` | Set to `true` first, after verifying recovery access. Enables manual destruction and scheduled reconciliation. Keep on during rollback. |
| `ROUTE66_AZURE_ENABLED` | Set to `true` for authorised manual deployments and live tests. Also required for any future release. |
| `ROUTE66_CI_SQL_SERVER` | Set to `true` only after approval of the [SQL Server container terms](https://go.microsoft.com/fwlink/?linkid=857698) for CI. A live run always requires SQL Server. |
| `ROUTE66_AZURE_PR_ENABLED` | Set to `true` last, after the isolation and recovery trials. |
| `ROUTE66_RELEASE_SQL_SERVER` | Additional SQL Server opt-in required only by the protected tag workflow. |

### PR execution and the merge check

[Component tests](../../../.github/workflows/component-tests.yml) runs on open, reopen, synchronization and ready-for-review. The [default-branch coordinator](../../../.github/workflows/azure-pr-tests.yml) serializes completed events. It verifies the workflow, run, attempt, repository, open PR, maintainer identities and current base, head and merge parents through GitHub. No fork, bot, draft, stale or duplicate success qualifies. For sensitive changes, obtain independent maintainer approval on this exact head and rerun **Component tests** if approval comes later. The sensitive set includes workflows, build scripts, infrastructure, dependency inputs, unknown paths and both sides of renames. A single maintainer cannot self-approve. Promote reviewed external changes through a trusted branch.

The coordinator posts `Route66 / Azure integration` to the PR head and checks the evidence again before applying and reporting success. Require this status where supported. During merge review, confirm the successful run URL, current approval, PR number and **both** full SHAs in `PR <number> base <sha> merge <sha>` against the current main and PR merge commit. GitHub statuses follow the head even when the base changes. A missing, skipped, pending, failed or stale result is insufficient. Refresh the branch and rerun Component tests if the base changed. A new coordinator run is required for a new test. Never rerun a stale coordinator to obtain a pass.

The [integration workflow](../../../.github/workflows/integration-tests.yml) uses separate hosted runners. Only [trusted infrastructure jobs](../../../.github/workflows/azure-terraform.yml) can request Azure tokens. They materialize the original committed Terraform root in a private directory, verify group and identity, check state and ownership and apply only an inspected saved plan. [The plan guard](../../../build/azure_plan.py) limits changes to the derived namespace, rule and account. No PR code runs on those runners.

Two runners must be available simultaneously. The test runner sends an ephemeral age recipient. The infrastructure runner sends only encrypted temporary service credentials and identifying metadata. The [handoff](../../../build/azure_handoff.py) checks same-run artifact IDs, digests, size, context and expiry. The private key stays on the test runner. Dedicated cleanup removes both artifacts, with one-day retention as fallback. The [launcher](../../../build/run_live_tests.py) copies the candidate without Git metadata into a non-root Docker workload with no runner control files, Docker socket, backend credentials, publishing access or Azure management token. **The candidate can read the temporary service credentials and has outbound network access.** This is a trusted-code test.

The full solution runs in Release with RabbitMQ, PostgreSQL, a MongoDB replica set and SQL Server in containers. The launcher checks the expected Azure endpoints and TLS before execution. The trusted [TRX verifier](../../../build/verify_azure_test_results.py) requires fresh results from every expected assembly, all Service Bus and Azure Tables scenarios (including parameter variants), and zero skips. Only aggregate counts and run evidence go to GitHub. The test job times out after 60 minutes. Closing or changing the PR requests early termination during testing. Cleanup has its own 30-minute timeout. Each infrastructure job reserves its final four minutes for shutdown. A Terraform timeout sends one interrupt and allows up to two minutes to persist state and release the lease. If a lease remains, escalate to the backend owner to verify that every writer has stopped.

## Local usage

Validate the root in a clean checkout without Azure access.

```sh
cd deploy/azure/terraform
terraform fmt -check -recursive
terraform init -backend=false -input=false -lockfile=readonly
terraform validate -no-color
terraform test -no-color
```

From the repository root, run `python -B -m unittest discover -s build -p "test_*.py"`. Install age 1.4.0 for the encryption round trip. For local library testing use the [simulator and containers](../../../README.md#running-the-tests).

For an authorised local demo use a **separate** disposable group and private backend outside the CI scope. Never share the active record or CI state. From a clean Terraform directory use a private copy of [backend.hcl.example](backend.hcl.example) named `backend.hcl`. Set the group, account, container and a new unique demo key. Select the approved Azure CLI subscription and set `ARM_USE_CLI=true` and `ARM_USE_OIDC=false` without other credential overrides. In an ignored `demo.auto.tfvars` provide `subscription_id`, `resource_group`, `location`, a unique `deployment_id` starting with `demo-`, `pr_number = "0"`, `revision` from `git rev-parse HEAD`, and `created_at` and `expires_at` in UTC seconds such as `2026-01-01T12:00:00Z`. Use the current time and at most a two-hour interval. The expiry tag does not trigger CI cleanup for demos.

In a private terminal run `terraform init -backend-config=backend.hcl -lockfile=readonly` and `terraform plan -lock-timeout=90s -out=tfplan`. Inspect the group, names, tags and three creates, then apply only that plan with `terraform apply -lock-timeout=90s tfplan`. Use the [Service Bus demo](../../../demo/servicebus/README.md#test-namespace-from-terraform) while the deployment is active. When finished, run `terraform plan -destroy -lock-timeout=90s -out=tfplan`, verify only those exact resources will be removed, then apply that plan. Confirm actual absence. Keep all state, plan files and terminal output private.

## First authorised trial

1. From **Actions**, run [Azure CI preflight](../../../.github/workflows/azure-preflight.yml) manually on the reviewed `main` revision before federation. Require a passing identity check, both handoff jobs and artifact deletion. The identity job prints only which [GitHub subject format](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) matched the exact main branch, repository and owner IDs. The other runners exchange synthetic data through the live handoff code. This consumes runner time and requires no Azure login or secrets. Stop on a mismatch. A custom subject that depends on the caller or event requires verification on the actual workflow path.
2. Verify the admission policy, federation and negative permission tests above. Enable recovery and the general Azure switch, leaving automatic PR runs off.
3. Use [Terraform Azure plan](../../../.github/workflows/terraform-azure-plan.yml) on main. A manual plan gets its own ID and creates no test resources. [Terraform Azure apply](../../../.github/workflows/terraform-azure-apply.yml) requires `APPLY`, makes its own checked plan and leaves a short-lived deployment for deliberate recovery testing. Use **Terraform Azure destroy** immediately with its original ID and `DESTROY`.
4. Dispatch **Integration tests** on main with Azure and SQL Server selected. Verify one new state key, both live endpoints, every suite, the confirmed teardown and unchanged neighbouring state. Default manual execution uses Azurite without Service Bus. A partial run is never live evidence.
5. Exercise a failed apply, test failure, lock contention, cancellation, interrupted runner and cleanup-only retry. Verify the alert, recovery and billing evidence. Test fork, duplicate and rapid PR changes in a controlled rollout with trusted maintainers. Enable automatic admission only after verifying these controls. Do not use a release tag for a trial.

## Migration and interrupted runs

1. Disable `ROUTE66_AZURE_PR_ENABLED` and `ROUTE66_AZURE_ENABLED` to stop new spending. Keep recovery enabled and preserve the original settings, identity and backend. A failed or cancelled action may still be billable.
2. Find the original `ci-<run-id>-<attempt>` in the provisioning summary or active record. Verify repository and run IDs, trusted revision, fingerprint, timestamps, group, IDs, tags, state lineage and any leases. Do not release a lock automatically or reuse a deployment ID. A cleanup-only retry uses the original attempt for both Azure state and handoff artifacts. Start a fresh complete workflow for a new deployment.
3. [Terraform Azure destroy](../../../.github/workflows/terraform-azure-destroy.yml) accepts the original ID with `DESTROY` on main after the owner run completes. The independent schedule runs at minutes 17 and 47 UTC and attempts recovery only after two hours. Schedules can be delayed. Check GitHub failure notifications and monitor open records separately. A failed apply has an immediate cleanup path even if the test runner is waiting.
4. Recovery rechecks the original trusted Terraform revision and conditional run record. It verifies all ownership tags and permits additional Azure Policy tags. It imports a missing state entry only for an exact owned target after partial creation. It inspects a fresh destroy plan, retries transient failures and checks both Terraform state and Azure resource IDs. A remaining resource, lock, ambiguous tag, missing proof or changed target blocks further work. Escalate to the owner to reconcile manually before retrying. Never delete a group, erase state or sweep by name prefix.
5. Verify the group is empty, the backend is intact, the active record is clean and historical state is protected. A late resource or state entry invalidates a clean record. Escalate the discrepancy before resuming submissions. For older deployments or local demos use their original checkout and backend, review each planned deletion and confirm absence manually. Restore new submissions only after the owner confirms recovery.
