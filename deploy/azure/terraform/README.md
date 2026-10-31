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

## Running it yourself

```sh
cd deploy/azure/terraform
az login
export ARM_SUBSCRIPTION_ID=<subscription id>
terraform init
terraform apply

export ROUTE66_SERVICEBUS_CONNECTION_STRING="$(terraform output -raw servicebus_connection_string)"
export ROUTE66_AZURE_TABLES_CONNECTION_STRING="$(terraform output -raw storage_connection_string)"
dotnet test ../../../src/Route66.slnx

terraform destroy
```

The state is kept locally, in `terraform.tfstate`, which Git ignores. Keep it until you've run `terraform destroy`.

## Setting up the workflow

The workflow signs in to Azure with OpenID Connect, so no Azure secret is stored in GitHub. It needs the following, once.

**1. An app registration that trusts the workflow.** The workflow's job runs in the GitHub environment `integration-tests`, so the federated credential trusts that environment, whichever branch the workflow runs on:

```sh
az ad app create --display-name route66-integration-tests
app_id="$(az ad app list --display-name route66-integration-tests --query '[0].appId' -o tsv)"
az ad sp create --id "$app_id"
az ad app federated-credential create --id "$app_id" --parameters '{
  "name": "github-integration-tests",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:<owner>/<repository>:environment:integration-tests",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

**2. Permission to create the resources.** The workflow creates a resource group, so the app needs Contributor on the subscription. Contributor also lets it register the two resource providers. Use a subscription kept for testing if you can:

```sh
az role assignment create --assignee "$app_id" --role Contributor --scope "/subscriptions/<subscription id>"
```

**3. Three GitHub secrets.** Add them to the repository, or to the `integration-tests` environment:

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID` | The app registration's application (client) ID, `$app_id` |
| `AZURE_TENANT_ID` | `az account show --query tenantId -o tsv` |
| `AZURE_SUBSCRIPTION_ID` | The subscription the resources go in |

The environment can also require a reviewer before each run. That's worth doing, since a run costs money.

**4. Running it:** from the repository's Actions tab, run **Integration tests**. It has three inputs:
- `azure`: create the Azure resources (on by default). Without them, the Azure Tables tests use Azurite and the Service Bus namespace tests are skipped.
- `sql_server`: also run the SQL Server saga store tests. This starts the SQL Server container, which means accepting [its licence terms](https://go.microsoft.com/fwlink/?linkid=857698), so it's off by default.
- `location`: the Azure region.

## If a run is cut short

The workflow destroys the resources even when tests fail. If the runner itself is lost, though, the state goes with it, and the resource group stays behind. Find leftovers by their tag and delete them:

```sh
az group list --tag purpose=route66-integration-tests --query '[].{name:name, run:tags.run}' -o table
az group delete --name <resource group> --yes
```
