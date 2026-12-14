# Terraform for local and CI integration tests

Status: implementation in progress; static Terraform/workflow checks and live Azure verification remain pending.

## Objective

Adapt `deploy/azure/terraform` so the same test infrastructure can be operated locally using an existing Azure CLI login and from GitHub Actions using OIDC. Use durable remote state to support isolated runs and recovery, based on the patterns in `D:\src\gsoulavy\azure-fn-poc`.

## Current state and reference

- Route66 already creates a resource group, Standard Service Bus namespace, authorization rule, and storage account for integration tests (`deploy/azure/terraform/main.tf`). Preserve existing resource addresses, inputs and test connection-string outputs.
- The integration workflow already configures GitHub OIDC, but uses local runner state. It attempts destruction in the test job; runner loss or cancellation can leave resources behind (`.github/workflows/integration-tests.yml`, `deploy/azure/terraform/README.md`).
- Azure-disabled runs use Azurite; the release workflow calls the integration workflow and depends on its success. Preserve both paths.
- The workflow runs `src/Route66.sln`, but the checked-in solution is `src/Route66.slnx`. Correct the test command.
- The reference `azure-fn-poc/deploy/terraform/azure/providers.tf` uses a partial Azure backend and explicit CLI/OIDC selection. Its `.github/workflows/terraform-azure-{plan,apply,destroy}.yml` separate lifecycle actions and use a saved plan for apply. It uses OpenTofu; retain Route66's existing Terraform toolchain and provider lock instead of copying its application resources.
- Terraform state contains the existing test connection strings even when outputs are marked sensitive. Restrict access to state and plans; never publish them as ordinary artifacts or print credentials.

## Design

### Authentication and backend

Use a partial `azurerm` backend backed by a separately managed Azure Storage account and private blob container. Configure Entra data-plane authentication (`use_azuread_auth`) rather than storage account keys. Use the supported `ARM_*` variables consistently for provider and backend:

| Setting | Local | GitHub Actions |
|---|---|---|
| Authentication | Existing `az login` session | Federated GitHub OIDC identity |
| `ARM_USE_CLI` / `ARM_USE_OIDC` | `true` / `false` | `false` / `true` |
| Subscription and tenant | Explicitly select the Azure CLI account and derive IDs | Existing `AZURE_SUBSCRIPTION_ID` and `AZURE_TENANT_ID` secrets |
| Client ID | Unset for interactive user login | Existing `AZURE_CLIENT_ID` secret |

Both identities require appropriate management-plane permissions for the test resources and **Storage Blob Data Contributor** on the state container. Subscription Contributor does not by itself grant blob data-plane access. Document state-account bootstrap, role assignment, network access and clearing conflicting credential environment variables. Backend coordinates are supplied to `terraform init`, independently of Terraform input variables.

### State isolation

Use keys `route66/<subscription-id>/<deployment-id>.tfstate`. Integration runs use `ci-<github.run_id>-<github.run_attempt>`; local and manual operations require an explicit stable deployment ID. Validate IDs and use the exact original ID and backend coordinates for recovery. Keep region outside the key so changing it cannot silently select empty state. Document isolated Terraform working directories or `TF_DATA_DIR` when switching targets.

Use backend locking and bounded lock timeouts. Serialize workflow operations on the same target without canceling an in-progress deployment. Record non-secret backend target identifiers for recovery. Backend storage must not be created inside or destroyed with the test resource group.

### Workflows

1. Add a Terraform plan workflow with credential-free PR formatting/validation and a manual authenticated plan.
2. Add a manual apply workflow that validates, generates a saved plan and applies that exact plan in the same run and checkout.
3. Add a guarded manual destroy workflow for named targets and interrupted CI runs. Use the existing `integration-tests` environment and restrict authenticated lifecycle workflows to trusted refs. PR validation must not expose secrets or OIDC permissions to untrusted code.
4. Update the existing integration workflow to initialize the run-specific remote state, validate, plan and apply, verify both connection-string outputs are nonempty, and mask full values and embedded keys before exporting them to tests.
5. Run `dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory test-results` and retain result upload. Ensure Azure-enabled tests actually execute rather than silently skip.
6. Use a separate `always()` cleanup job that checks out the same revision and reinitializes the same state, including after test failure or partial apply. Cleanup failures must fail the reusable workflow and block release. Preserve the Azure-disabled Azurite path without requiring Azure/backend settings.

An independent job and remote state improve recovery, but cannot guarantee cleanup after cancellation or record an Azure operation interrupted before state persistence. Document manual recovery and tag-based discovery for that case.

### Local usage and migration

Document complete PowerShell and Bash examples for selecting the account, initializing the backend, planning, applying, passing outputs to tests, and destroying the same target. Include container prerequisites and costs.

For existing local state, back it up securely, select a unique destination and use `terraform init -migrate-state`; inspect addresses and IDs and review the resulting plan for replacements. Do not use `-reconfigure` as a substitute for migration. Ignore local backend settings and saved plan files, but keep `.terraform.lock.hcl` tracked. Supply a placeholder-only backend configuration example.

## Implementation checklist

- [ ] Confirm the backend resource group, account, container, subscription, identity roles, network access and GitHub environment/federated subject.
- [ ] Check existing local state and deployments; decide whether migration is needed without exposing secrets.
- [ ] Extract provider configuration and add the partial backend while preserving current resources, provider features, constraints and lock file.
- [ ] Add backend example and Git ignores for local backend settings and saved plans.
- [ ] Implement plan, apply and destroy workflows, input validation, locking, trusted-ref restrictions and target-based concurrency.
- [ ] Update integration provisioning, test solution path, output handling and independent cleanup; preserve release and Azure-disabled behavior.
- [ ] Update `deploy/azure/terraform/README.md` with bootstrap, permissions, local execution, workflow setup, state migration and recovery.
- [ ] Record verification evidence against the criteria below.

## Acceptance criteria and verification

- [ ] `terraform -chdir=deploy/azure/terraform fmt -check -recursive`, clean `init -backend=false -input=false -lockfile=readonly`, and `validate -no-color` pass; lint workflows with `actionlint`.
- [ ] Fork PR checks work without Azure credentials or backend settings.
- [ ] An authenticated local user can plan, apply, retrieve test outputs without logging them, run tests and destroy; verify both documented shells.
- [ ] GitHub Actions performs equivalent operations using OIDC without a client secret or backend storage key.
- [ ] Replanning unchanged infrastructure has no unintended changes; local and CI targeting the same key see the same resources.
- [ ] Concurrent CI attempts are isolated, while conflicting operations against one target are serialized/locked.
- [ ] Azure-enabled runs execute Service Bus and Azure Tables tests; Azure-disabled runs continue to use Azurite without Azure configuration.
- [ ] Failed tests and partial provisioning trigger cleanup attempts and preserve failure results. Cleanup failure blocks release.
- [ ] An interrupted run can be recovered from a fresh checkout using its recorded target. If local-state migration is applicable, resource IDs are preserved and the subsequent plan has no unintended replacements.
- [ ] Git, logs and ordinary workflow artifacts contain no connection strings, access keys, raw state or saved plans; state storage survives test-resource destruction.

## Dependencies and open questions

- Existing backend coordinates, Azure subscription and role assignments are not established by repository inspection. Provisioning/role changes and live Azure validation require explicit authorization.
- Terraform, Azure CLI and `actionlint` were not found on the session PATH during planning. Availability and login must be verified in the implementation environment.
- GitHub environment configuration, OIDC trust, role propagation and network reachability need live verification.
- Default to Terraform and GitHub Actions as used by Route66. Confirm if OpenTofu or a different pipeline platform is required.

## References

- [Terraform AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm): authentication, Blob roles and locking.
- [AzureRM 5.10 provider](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/website/docs/index.html.markdown): provider authentication settings.
- [AzureRM 5.10 OIDC guidance](https://github.com/hashicorp/terraform-provider-azurerm/blob/v5.10.0/website/docs/guides/service_principal_oidc.html.markdown).
- [Terraform init](https://developer.hashicorp.com/terraform/cli/commands/init): state migration versus reconfiguration.

## Implementation verification

- `python -m unittest discover -s build -p test_verify_azure_test_results.py -v`: three result-checker tests passed.
- `bash -n deploy/azure/terraform/init-ci.sh` and `git diff --check`: passed.
- `dotnet test src/Route66.slnx --configuration Release`: failed on `SagaRegistrationTests.Add_WhenTheSagaHasNoStartingMessage_Throws` and `SagaTests.CancelsWith_WhenTheHandlerReturns_ClearsTheSagaStateAndPublishesItsEvent`; real Azure and other service-dependent tests were skipped without their services.
- Terraform, Azure CLI and actionlint were unavailable. Terraform formatting/validation, workflow linting, and all Azure/OIDC/state/recovery acceptance criteria remain unverified. No Azure deployment or resource changes were performed.
