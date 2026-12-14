# Azure resources for the integration tests

This Terraform configuration creates what Route66's tests need in Azure:

- **Service Bus:** a namespace for the Service Bus transport's namespace tests.
- **Storage:** an account for the Azure Tables saga store's tests.

The [Integration tests workflow](../../../.github/workflows/integration-tests.yml) creates them for each run and destroys them afterwards. You can also run the configuration yourself.

The [Release workflow](../../../.github/workflows/release.yml) runs the Integration tests workflow before it publishes, so the setup below serves both.

It is test infrastructure only. Applications create their own production resources.

## What it creates

| Resource | Name | Settings |
|---|---|---|
| Resource group | `route66-tests-<suffix>` | Holds everything else. Destroying it removes anything the tests left behind. |
| Service Bus namespace | `route66-tests-<suffix>` | Standard tier (topics need it), TLS 1.2 minimum, SAS authentication on |
| Namespace authorization rule | `route66-tests` | Manage, Send and Listen, because the tests create their own queues and topics with `EnsureCreated()` |
| Storage account | `route66tests<suffix>` | StorageV2, Standard LRS, TLS 1.2 minimum, HTTPS only, no public blob access, shared key on |

`<suffix>` is six random lowercase letters and digits, so runs don't collide. Every resource is tagged:
- `purpose = route66-integration-tests`;
- `run` with the creating run, for example `github-<run id>-<attempt>`, or `local`.

| Variable | Default | What it does |
|---|---|---|
| `location` | `westeurope` | Azure region |
| `name_prefix` | `route66-tests` | Start of every name. Lowercase letters, digits and hyphens, with at most 18 letters and digits. |
| `run_id` | `local` | The `run` tag |
| `tags` | `{}` | Extra tags |

| Output | Use |
|---|---|
| `servicebus_connection_string` (sensitive) | `ROUTE66_SERVICEBUS_CONNECTION_STRING` |
| `storage_connection_string` (sensitive) | `ROUTE66_AZURE_TABLES_CONNECTION_STRING` |
| `resource_group_name`, `servicebus_namespace_name`, `storage_account_name` | Finding the resources |

**Cost:** Service Bus Standard has a base charge billed by the hour, so a run costs about an hour of it. The storage account costs next to nothing. Resources only cost money while they exist, which is why the workflow is started by hand and always destroys them.

**Versions:**
- Terraform 1.9 or later; the workflow uses 1.16.6.
- azurerm 5.10.0 and random 3.9.1, recorded in `.terraform.lock.hcl` for Linux, macOS and Windows.
- azurerm 5 no longer registers resource providers by itself. The provider block registers `Microsoft.ServiceBus` and `Microsoft.Storage` if the subscription doesn't have them yet.

## State and prerequisites

Terraform stores state in an independently managed Azure Blob container, not in the disposable test resource group. State and saved plans contain connection strings, even though the outputs are marked sensitive. Restrict access, do not commit or upload state or plans, and never print their contents in logs. The backend uses Microsoft Entra authentication, not storage account keys.

An administrator must provide a storage account and private container, accessible to both developer and GitHub runners. Give both identities **Storage Blob Data Contributor** on the container. Give the deployment identity permission to create/delete the test resource group and register the Service Bus and Storage resource providers; subscription Contributor is one option for an isolated test subscription. Contributor does not grant Blob data-plane access. Role assignments can take time to propagate.

For a new backend, an administrator can create a separate resource group, storage account and container, then assign the data role to each principal. The following Bash example creates Azure resources and role assignments; review names, subscription, cost and access before running it:

```sh
az account set --subscription '<subscription-id>'
az group create --name '<state-resource-group>' --location westeurope
az storage account create --resource-group '<state-resource-group>' --name '<globally-unique-state-account>' --location westeurope --sku Standard_LRS --min-tls-version TLS1_2 --allow-blob-public-access false
az role assignment create --assignee-object-id '<principal-object-id>' --assignee-principal-type '<User-or-ServicePrincipal>' --role 'Storage Blob Data Contributor' --scope '/subscriptions/<subscription-id>/resourceGroups/<state-resource-group>/providers/Microsoft.Storage/storageAccounts/<globally-unique-state-account>'
az storage container create --account-name '<globally-unique-state-account>' --name tfstate --auth-mode login
```

Repeat the role assignment for each developer and CI principal; after container creation the role can instead be scoped to the container. Ensure network rules permit access from the local machine and GitHub-hosted runners. Configure an appropriate retention, recovery and access policy for sensitive state.

State keys are `route66/<lowercase-subscription-id>/<deployment-id>.tfstate`. CI uses `ci-<run-id>-<attempt>`. Locally choose a unique stable ID, 1–63 lowercase letters/digits with optional interior hyphens. Reuse the exact key to manage or recover the same resources. Region is not part of the key. Use separate checkouts or `TF_DATA_DIR` when working with multiple targets concurrently; do not switch a working directory to another backend while an operation is running.

## Local usage

Install Terraform, Azure CLI and .NET 10; other integration tests also need their services/containers as described in the repository README. Select the intended subscription with `az account set`. Clear conflicting `ARM_CLIENT_ID`, `ARM_CLIENT_SECRET`, `ARM_OIDC_TOKEN`, `ARM_ACCESS_KEY`, and other service-principal/certificate overrides before using interactive CLI credentials. Do not echo connection strings or enable shell tracing.

Before running either example, copy `deploy/azure/terraform/backend.hcl.example` to `backend.hcl` in the same directory if you do not already have one. Check the state account, container, resource group and key against the deployment you intend to manage. Use a dedicated test target. Both examples offer to destroy everything in that state after the tests or a partial apply. Run the whole block from the repository root so a failed initialization or plan stops the operation.

### Bash

```bash
(
  set -euo pipefail
  cd deploy/azure/terraform
  az login
  az account set --subscription '<subscription-id>'
  unset ARM_CLIENT_ID ARM_CLIENT_SECRET ARM_OIDC_TOKEN ARM_ACCESS_KEY
  export ARM_USE_CLI=true ARM_USE_OIDC=false
  ARM_SUBSCRIPTION_ID="$(az account show --query id -o tsv | tr '[:upper:]' '[:lower:]')"
  ARM_TENANT_ID="$(az account show --query tenantId -o tsv)"
  export ARM_SUBSCRIPTION_ID ARM_TENANT_ID
  terraform init -input=false -backend-config=backend.hcl -lockfile=readonly
  terraform validate
  terraform plan -lock-timeout=5m -out=apply.tfplan
  read -r -p 'Review the plan and type APPLY to continue: ' confirmation
  [[ "$confirmation" == APPLY ]] || exit 1

  cleanup() {
    unset ROUTE66_SERVICEBUS_CONNECTION_STRING ROUTE66_AZURE_TABLES_CONNECTION_STRING
    terraform plan -destroy -lock-timeout=5m -out=destroy.tfplan
    read -r -p 'Review the plan and type DESTROY to remove these resources: ' confirmation
    [[ "$confirmation" == DESTROY ]] || exit 1
    terraform apply -lock-timeout=5m destroy.tfplan
  }
  trap cleanup EXIT
  terraform apply -lock-timeout=5m apply.tfplan
  ROUTE66_SERVICEBUS_CONNECTION_STRING="$(terraform output -raw servicebus_connection_string)"
  ROUTE66_AZURE_TABLES_CONNECTION_STRING="$(terraform output -raw storage_connection_string)"
  [[ -n "$ROUTE66_SERVICEBUS_CONNECTION_STRING" && -n "$ROUTE66_AZURE_TABLES_CONNECTION_STRING" ]] || exit 1
  export ROUTE66_SERVICEBUS_CONNECTION_STRING ROUTE66_AZURE_TABLES_CONNECTION_STRING
  dotnet test ../../../src/Route66.slnx
)
```

### PowerShell 7.4 or later

```powershell
& {
    if ($PSVersionTable.PSVersion -lt [version]'7.4') { throw 'Use PowerShell 7.4 or later for native command error handling.' }
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $true
    Set-Location deploy/azure/terraform
    az login
    az account set --subscription '<subscription-id>'
    Remove-Item Env:ARM_CLIENT_ID, Env:ARM_CLIENT_SECRET, Env:ARM_OIDC_TOKEN, Env:ARM_ACCESS_KEY -ErrorAction SilentlyContinue
    $env:ARM_USE_CLI = 'true'
    $env:ARM_USE_OIDC = 'false'
    $env:ARM_SUBSCRIPTION_ID = (az account show --query id -o tsv).ToLowerInvariant()
    $env:ARM_TENANT_ID = az account show --query tenantId -o tsv
    terraform init -input=false -backend-config=backend.hcl -lockfile=readonly
    terraform validate
    terraform plan -lock-timeout=5m -out=apply.tfplan
    if ((Read-Host 'Review the plan and type APPLY to continue') -cne 'APPLY') { throw 'Apply cancelled.' }
    try {
        terraform apply -lock-timeout=5m apply.tfplan
        $env:ROUTE66_SERVICEBUS_CONNECTION_STRING = terraform output -raw servicebus_connection_string
        $env:ROUTE66_AZURE_TABLES_CONNECTION_STRING = terraform output -raw storage_connection_string
        if (!$env:ROUTE66_SERVICEBUS_CONNECTION_STRING -or !$env:ROUTE66_AZURE_TABLES_CONNECTION_STRING) {
            throw 'Missing Azure test settings.'
        }
        dotnet test ../../../src/Route66.slnx
    } finally {
        Remove-Item Env:ROUTE66_SERVICEBUS_CONNECTION_STRING, Env:ROUTE66_AZURE_TABLES_CONNECTION_STRING -ErrorAction SilentlyContinue
        terraform plan -destroy -lock-timeout=5m -out=destroy.tfplan
        if ((Read-Host 'Review the plan and type DESTROY to remove these resources') -cne 'DESTROY') { throw 'Destroy cancelled.' }
        terraform apply -lock-timeout=5m destroy.tfplan
    }
}
```

Check test results to confirm the Azure tests did not skip. If you decline destruction or cleanup fails, recover the same target using the instructions below. Service Bus Standard incurs charges while provisioned.

## GitHub Actions setup

Configure the `integration-tests` environment with `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID` secrets. Its Entra app registration needs a federated credential with issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`, and subject `repo:<owner>/<repository>:environment:integration-tests`. Restrict environment deployment branches and consider required reviewers; the environment identity is powerful and may be used by other workflows trusted by that environment.

Set environment or repository variables `TERRAFORM_STATE_RESOURCE_GROUP_NAME`, `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME`, and `TERRAFORM_STATE_CONTAINER_NAME`. Ensure the identity has both management and Blob data roles as described above.

**Integration tests** records a new target each time the test job runs, before provisioning begins. The independent cleanup job reuses that target even when only cleanup is retried. If the target is unavailable or the subscription or backend settings have changed, cleanup stops before Terraform runs. Use the provisioning summary to recover the original target. With `azure=false` the workflow uses Azurite and skips Service Bus namespace tests. `sql_server=true` accepts the SQL Server container licence terms. The Release workflow invokes the Azure-enabled integration workflow and waits for cleanup before publishing.

The separate **Terraform Azure plan**, **apply**, and **destroy** workflows accept a deployment ID and location. Apply and destroy require their respective confirmation text and run only on `main`. Plan and apply do not share a plan artifact: apply creates and applies its own current plan. Standalone deployments persist until destroyed. Pull-request validation runs without Azure credentials.

## Migration and interrupted runs

If you have existing local state, preserve a secure backup and select an unused backend key first. In the previously initialized working directory, configure the new backend and run `terraform init -migrate-state -backend-config=backend.hcl`; verify resource IDs and inspect the next plan before applying. Do not use `-reconfigure` instead of migrating. State and backups contain secrets.

For interrupted CI, use deployment ID `ci-<run-id>-<attempt>` from the original workflow and the same backend coordinates/subscription. Run the manual destroy workflow on `main`, or initialize the same key locally and review a destroy plan. The state key is printed in workflow summaries. Cancellation or runner/service failure may prevent cleanup, and a resource created before state was persisted may not be in state. As a fallback, inspect `az group list --tag purpose=route66-integration-tests` and the `run` tag; only after confirming ownership explicitly delete a leftover resource group. Never delete the separate state backend as part of test cleanup.
