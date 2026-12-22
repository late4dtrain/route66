# Azure resources for the integration tests

This optional Terraform configuration creates a Service Bus namespace for the [broker integration tests](../../../src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md) and a storage account for the [Azure Tables saga store tests](../../../src/Late4dTrain.Route66.Sagas.Tests/README.md). Both projects also have local tests that run without Azure.

The [Integration tests workflow](../../../.github/workflows/integration-tests.yml) provisions the resources when its `azure` input is enabled and requests cleanup afterwards. The [Release workflow](../../../.github/workflows/release.yml) calls the integration workflow before publishing.

Use a dedicated test subscription where possible. Azure resources can incur charges. The configuration creates a disposable resource group and allows Terraform to remove the entire group, including additional resources you place in it. Keep the [state backend](#state-and-prerequisites) separate.

## What it creates

| Resource | Name | Settings |
|---|---|---|
| Resource group | `route66-tests-<suffix>` | Holds everything else. Destroying it removes anything the tests left behind. |
| Service Bus namespace | `route66-tests-<suffix>` | Standard tier (topics need it), TLS 1.2 minimum, SAS authentication on |
| Namespace authorization rule | `route66-tests` | Manage, Send and Listen, because the tests create their own queues and topics with `EnsureCreated()` |
| Storage account | `route66tests<suffix>` | StorageV2, Standard LRS, TLS 1.2 minimum, HTTPS only, no public blob access, shared key on |

`<suffix>` consists of six random lowercase letters and digits. The resource group, namespace and storage account carry the tags `purpose = route66-integration-tests` and `run`. The latter identifies the creating run, for example `github-<run id>-<attempt>` or `local`.

| Variable | Default | What it does |
|---|---|---|
| `location` | `westeurope` | Azure region |
| `name_prefix` | `route66-tests` | Prefix for the group and namespace. Use lowercase letters, digits and hyphens, starting with a letter and ending with a letter or digit. The storage account drops hyphens and allows up to 18 letters and digits in the prefix. |
| `run_id` | `local` | The `run` tag |
| `tags` | `{}` | Extra tags |

| Output | Use |
|---|---|
| `servicebus_connection_string` (sensitive) | `ROUTE66_SERVICEBUS_CONNECTION_STRING` |
| `storage_connection_string` (sensitive) | `ROUTE66_AZURE_TABLES_CONNECTION_STRING` |
| `resource_group_name`, `servicebus_namespace_name`, `storage_account_name` | Finding the resources |

The [version constraints](versions.tf) require Terraform 1.9 or later. The [provider configuration](providers.tf) requests registration of `Microsoft.ServiceBus` and `Microsoft.Storage`. The workflow uses Terraform 1.16.6. The [lock file](.terraform.lock.hcl) records azurerm 5.10.0 and random 3.9.1.

## State and prerequisites

The [Azure Blob backend](backend.tf) uses Microsoft Entra authentication and an independently managed container outside the disposable test resource group. State and saved plans contain connection strings, even though the outputs are marked sensitive. Restrict access, keep state and plans out of source control and build artifacts, and never print their contents in logs.

An administrator must provide a storage account and private container accessible from developer machines and GitHub runners. Give each identity **Storage Blob Data Contributor** on the container. The deployment identity also needs permission to create and delete the test resource group and register the Service Bus and Storage resource providers. Subscription Contributor is one option for an isolated test subscription. Contributor alone does not grant Blob data-plane access. Role assignments can take time to propagate.

For a new backend, an administrator can create a separate resource group, storage account and container. The following Bash example creates Azure resources and assigns a data role to the principal that creates the container. Replace the placeholders and review names, subscription, cost and access before running it.

```sh
az account set --subscription '<subscription-id>'
az group create --name '<state-resource-group>' --location westeurope
az storage account create --resource-group '<state-resource-group>' --name '<globally-unique-state-account>' --location westeurope --sku Standard_LRS --min-tls-version TLS1_2 --allow-blob-public-access false
az role assignment create --assignee-object-id '<principal-object-id>' --assignee-principal-type '<User-or-ServicePrincipal>' --role 'Storage Blob Data Contributor' --scope '/subscriptions/<subscription-id>/resourceGroups/<state-resource-group>/providers/Microsoft.Storage/storageAccounts/<globally-unique-state-account>'
az storage container create --account-name '<globally-unique-state-account>' --name tfstate --auth-mode login
```

After container creation, scope the data role to that container for each developer and CI principal. Ensure network rules permit access from the local machine and GitHub-hosted runners. Configure an appropriate retention, recovery and access policy for sensitive state.

State keys follow `route66/<lowercase-subscription-id>/<deployment-id>.tfstate`. CI uses `ci-<run-id>-<attempt>`. Locally choose a unique stable ID of 1–63 lowercase letters or digits with optional interior hyphens. Reuse the exact key to manage or recover the same resources. Region is independent of the key. Use separate checkouts or `TF_DATA_DIR` when working with multiple targets concurrently. Keep the working directory on the same backend throughout an operation.

## Local usage

Install Terraform, Azure CLI and the .NET 10 SDK. Other integration tests require their own [services and containers](../../../README.md#running-the-tests). Select the intended subscription with `az account set`. Clear conflicting `ARM_CLIENT_ID`, `ARM_CLIENT_SECRET`, `ARM_OIDC_TOKEN`, `ARM_ACCESS_KEY` and other service-principal or certificate overrides before using interactive CLI credentials. Do not echo connection strings or enable shell tracing.

Before running either example, copy [backend.hcl.example](backend.hcl.example) to `backend.hcl` in the same directory if you do not already have one. Check the state account, container, resource group and key against the deployment you intend to manage. Use a dedicated test target. Both examples offer to destroy everything in that state after the tests or a partial apply. Run the whole block from the repository root so a failed initialization or plan stops the operation.

For the [Service Bus demo](../../../demo/servicebus/README.md#test-namespace-from-terraform) or [mixed demo](../../../demo/mixed/README.md#what-you-need), use the Bash example and replace the `dotnet test` line with `read -r -p 'Press Enter after stopping the demo hosts' done_with_demo`. Leave that terminal open at the prompt while you run the demos. When you press Enter, the cleanup function will offer a destroy plan.

### Bash

```bash
(
  set +x
  set -euo pipefail
  cd deploy/azure/terraform
  az login
  az account set --subscription '<subscription-id>'
  az account show --query '{name:name, id:id}' -o table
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
  dotnet test ../../../src/Route66.slnx --configuration Release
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
    az account show --query '{name:name, id:id}' -o table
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
        dotnet test ../../../src/Route66.slnx --configuration Release
    } finally {
        Remove-Item Env:ROUTE66_SERVICEBUS_CONNECTION_STRING, Env:ROUTE66_AZURE_TABLES_CONNECTION_STRING -ErrorAction SilentlyContinue
        terraform plan -destroy -lock-timeout=5m -out=destroy.tfplan
        if ((Read-Host 'Review the plan and type DESTROY to remove these resources') -cne 'DESTROY') { throw 'Destroy cancelled.' }
        terraform apply -lock-timeout=5m destroy.tfplan
    }
}
```

Check test results to confirm the Azure tests ran. If you decline destruction or cleanup fails, [recover the same target](#migration-and-interrupted-runs). Service Bus Standard can incur charges while provisioned.

## GitHub Actions setup

### App registration

The workflows sign in to Azure with OpenID Connect using the `integration-tests` environment. Restrict environment deployment branches and consider required reviewers. Other workflows trusted by that environment can use its identity. If you need a new Entra app registration, replace `<owner>/<repository>` with the repository slug before running this Bash example.

```bash
app_id="$(az ad app create --display-name route66-integration-tests --query appId -o tsv)"
az ad sp create --id "$app_id"
az ad app federated-credential create --id "$app_id" --parameters '{
  "name": "github-integration-tests",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:<owner>/<repository>:environment:integration-tests",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

Assign the service principal the management and Blob data roles described in [state and prerequisites](#state-and-prerequisites). Configure these secrets in the `integration-tests` environment and the backend variables at environment or repository level.

| Setting | Type | Value |
|---|---|---|
| `AZURE_CLIENT_ID` | Secret | App registration's application ID, `$app_id` in the example |
| `AZURE_TENANT_ID` | Secret | Directory ID from `az account show --query tenantId -o tsv` |
| `AZURE_SUBSCRIPTION_ID` | Secret | Subscription used for deployments |
| `TERRAFORM_STATE_RESOURCE_GROUP_NAME` | Variable | Resource group containing the persistent backend |
| `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME` | Variable | Backend storage account |
| `TERRAFORM_STATE_CONTAINER_NAME` | Variable | Private state container, such as `tfstate` |

### Workflow inputs

Select [Integration tests](../../../.github/workflows/integration-tests.yml) in the repository's Actions tab and choose `main` for a manual run. Restrict the `integration-tests` environment to the `main` branch and trusted `v*` release tags. Restrict who can create and update those tags before granting Azure access.

| Input | Default | Effect |
|---|---|---|
| `azure` | On | Provisions Azure resources. Turn off to use Azurite for Azure Tables and skip Service Bus namespace tests. |
| `sql_server` | Off | Starts SQL Server for the saga, inbox and outbox provider tests, which involves accepting [its licence terms](https://go.microsoft.com/fwlink/?linkid=857698). |
| `location` | `westeurope` | Selects the Azure region. |

With Azure enabled, the test job records a new target before provisioning. [init-ci.sh](init-ci.sh) initializes the backend and writes only the deployment ID to the workflow summary. Use the original subscription and deployment ID to reconstruct the state key privately. The job runs `dotnet test src/Route66.slnx --configuration Release`, then [checks the TRX results](../../../build/verify_azure_test_results.py) for enabled suites.

The workflow also starts RabbitMQ, PostgreSQL and a MongoDB replica set in containers. It sets separate MongoDB variables for Sagas, Inbox and Outbox. The SQL Server opt-in covers all three features. These databases are outside Terraform. For local runs, see the [test settings](../../../README.md#running-the-tests).

Result checks require Azure Tables in both modes. With `azure` enabled, the workflow also requires the Service Bus namespace tests. With `azure` disabled, Azurite provides Tables and Service Bus coverage is skipped. Tables persists a single saga entity. Transactional Inbox and Outbox tests require a supported relational database or MongoDB replica set.

The independent cleanup job reuses the original target even when only cleanup is retried. If the target is missing or the subscription or backend settings have changed, cleanup stops before Terraform runs. Use the provisioning summary to recover the original target. The Release workflow invokes the Azure-enabled integration workflow and waits for cleanup before publishing.

### Standalone deployments

The manual [plan](../../../.github/workflows/terraform-azure-plan.yml), [apply](../../../.github/workflows/terraform-azure-apply.yml) and [destroy](../../../.github/workflows/terraform-azure-destroy.yml) workflows run their Azure jobs on `main` and take a deployment ID and location. Apply requires `APPLY` and creates its own fresh plan. The deployment persists until you run destroy with the original ID and region and confirm with `DESTROY`. Pull-request validation runs without Azure credentials.

## Migration and interrupted runs

If you have existing local state, preserve a secure backup and select an unused backend key first. In the previously initialized working directory, configure the new backend and run `terraform init -migrate-state -backend-config=backend.hcl`. Verify resource IDs and inspect the next plan before applying. Avoid `-reconfigure` during migration because it skips copying state. State and backups contain secrets.

For interrupted CI, use deployment ID `ci-<run-id>-<attempt>` from the original workflow summary, the same backend coordinates, subscription and region. Run the manual destroy workflow on `main`, or initialize the same key locally and review a destroy plan. For an interrupted local run, reuse your original `backend.hcl` and review a destroy plan.

Cancellation or runner failure may prevent cleanup, and resources created before state was persisted can be missing from it. As a fallback, list the test groups, compare the `run` tag with the failed run and verify ownership and contents before removing any leftover group. Never delete the separate state backend during test cleanup.

```sh
az group list --tag purpose=route66-integration-tests --query '[].{name:name, run:tags.run}' -o table
az resource list --resource-group "<verified test group>" -o table
```
