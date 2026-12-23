# Only the independently reviewed operator verifies Entra and creates a FIC.
locals {
  main      = var.trusted_ref == "refs/heads/main"
  client    = local.main ? var.main_client_id : var.release_client_id
  principal = local.main ? var.main_principal_id : var.release_principal_id
  context   = local.main ? "ref:refs/heads/main" : "environment:azure-release"
  subject   = "repo:late4dtrain@${var.owner_id}/route66@${var.repository_id}:${local.context}"

  tests  = "/subscriptions/${var.subscription_id}/resourceGroups/${var.test_group}"
  suffix = substr(sha256("${lower(local.tests)}:${local.subject}"), 0, 20)

  # Only the disposable workload group. The state account is outside this scope.
  provision = [
    "Microsoft.Resources/subscriptions/resourceGroups/read",
    "Microsoft.Resources/subscriptions/resourceGroups/resources/read",
    # Verify the service role definitions and assignments before each live run.
    "Microsoft.Authorization/roleDefinitions/read",
    "Microsoft.Authorization/roleAssignments/read",
    "Microsoft.ServiceBus/namespaces/read",
    "Microsoft.ServiceBus/namespaces/write",
    "Microsoft.ServiceBus/namespaces/delete",
    "Microsoft.Storage/storageAccounts/read",
    "Microsoft.Storage/storageAccounts/write",
    "Microsoft.Storage/storageAccounts/delete",
    "Microsoft.ContainerInstance/containerGroups/read",
    "Microsoft.ContainerInstance/containerGroups/write",
    "Microsoft.ContainerInstance/containerGroups/delete",
    "Microsoft.Storage/storageAccounts/blobServices/generateUserDelegationKey/action",
    "Microsoft.Storage/storageAccounts/blobServices/containers/read",
    "Microsoft.Storage/storageAccounts/blobServices/containers/write",
  ]
  roles = var.enable_nonproduction_grants ? toset(["provision"]) : toset([])
}

resource "azurerm_role_definition" "access" {
  for_each           = local.roles
  name               = "Route66 nonproduction ${each.key} ${local.suffix}"
  role_definition_id = uuidv5("url", "route66/access/${local.suffix}/${each.key}")
  scope              = local.tests
  assignable_scopes  = [local.tests]

  permissions {
    actions = local.provision
    data_actions = [
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/delete",
    ]
  }
}

resource "azurerm_role_assignment" "access" {
  for_each           = local.roles
  name               = uuidv5("url", "route66/access/${local.suffix}/${each.key}/${local.principal}")
  scope              = local.tests
  principal_id       = local.principal
  principal_type     = "ServicePrincipal"
  role_definition_id = azurerm_role_definition.access[each.key].role_definition_resource_id
}

output "provisioning_access" {
  sensitive = true
  value = {
    issuer       = "https://token.actions.githubusercontent.com"
    audience     = "api://AzureADTokenExchange"
    subject      = local.subject
    tenant       = var.tenant_id
    subscription = var.subscription_id
    client       = local.client
    principal    = local.principal
    assignments  = { for key, role in azurerm_role_assignment.access : key => role.id }
  }
}
