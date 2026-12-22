# Only the independently reviewed operator verifies Entra and creates a FIC.
locals {
  main      = var.trusted_ref == "refs/heads/main"
  client    = local.main ? var.main_client_id : var.release_client_id
  principal = local.main ? var.main_principal_id : var.release_principal_id
  subject   = "repo:late4dtrain@${var.owner_id}/route66@${var.repository_id}:ref:${var.trusted_ref}"

  parent    = "/subscriptions/${var.subscription_id}/resourceGroups"
  tests     = "${local.parent}/${var.test_group}"
  operator  = "${local.parent}/${var.attestation_group}"
  container = "${local.operator}/providers/Microsoft.Storage/storageAccounts/${var.attestation_account}/blobServices/default/containers/${var.attestation_container}"
  suffix    = substr(sha256("${lower(local.tests)}:${local.subject}"), 0, 20)

  # AzureRM 5.10.0 writes the connection and vulnerability assessment policies
  # on server creation and reads the database policies during refresh.
  provision = [
    "Microsoft.Resources/subscriptions/resourceGroups/read",
    "Microsoft.Resources/subscriptions/resourceGroups/resources/read",
    "Microsoft.ServiceBus/namespaces/read",
    "Microsoft.ServiceBus/namespaces/write",
    "Microsoft.ServiceBus/namespaces/delete",
    "Microsoft.Storage/storageAccounts/read",
    "Microsoft.Storage/storageAccounts/write",
    "Microsoft.Storage/storageAccounts/delete",
    "Microsoft.Sql/servers/read",
    "Microsoft.Sql/servers/write",
    "Microsoft.Sql/servers/delete",
    "Microsoft.Sql/servers/administrators/read",
    "Microsoft.Sql/servers/administrators/write",
    "Microsoft.Sql/servers/azureADOnlyAuthentications/read",
    "Microsoft.Sql/servers/azureADOnlyAuthentications/write",
    "Microsoft.Sql/servers/connectionPolicies/read",
    "Microsoft.Sql/servers/connectionPolicies/write",
    "Microsoft.Sql/servers/sqlVulnerabilityAssessments/read",
    "Microsoft.Sql/servers/sqlVulnerabilityAssessments/write",
    "Microsoft.Sql/servers/restorableDroppedDatabases/read",
    "Microsoft.Sql/servers/firewallRules/read",
    "Microsoft.Sql/servers/firewallRules/write",
    "Microsoft.Sql/servers/firewallRules/delete",
    "Microsoft.Sql/servers/databases/read",
    "Microsoft.Sql/servers/databases/write",
    "Microsoft.Sql/servers/databases/delete",
    "Microsoft.Sql/servers/databases/backupLongTermRetentionPolicies/read",
    "Microsoft.Sql/servers/databases/backupShortTermRetentionPolicies/read",
    "Microsoft.Sql/servers/databases/geoBackupPolicies/read",
    "Microsoft.Sql/servers/databases/securityAlertPolicies/read",
    "Microsoft.Sql/servers/databases/transparentDataEncryption/read",
  ]
  blob_read = "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read"
  # This role contains exactly one data action. Exclude listing explicitly.
  read_condition = trimspace(<<-ABAC
    (
      ActionMatches{'${local.blob_read}'}
      AND NOT SubOperationMatches{'Blob.List'}
      AND (
        @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringEquals 'route66/${var.subscription_id}/active.json'
        OR @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringLike 'route66/${var.subscription_id}/records/ci-*.json'
      )
    )
  ABAC
  )

  roles = var.enable_nonproduction_grants ? {
    provision = { group = local.tests, scope = local.tests, actions = local.provision, data_actions = [] }
    attest    = { group = local.operator, scope = local.container, actions = [], data_actions = [local.blob_read] }
  } : {}
}

resource "azurerm_role_definition" "access" {
  for_each           = local.roles
  name               = "Route66 nonproduction ${each.key} ${local.suffix}"
  role_definition_id = uuidv5("url", "route66/access/${local.suffix}/${each.key}")
  scope              = each.value.group
  assignable_scopes  = [each.value.group]

  permissions {
    actions      = each.value.actions
    data_actions = each.value.data_actions
  }
}

resource "azurerm_role_assignment" "access" {
  for_each           = local.roles
  name               = uuidv5("url", "route66/access/${local.suffix}/${each.key}/${local.principal}")
  scope              = each.value.scope
  principal_id       = local.principal
  principal_type     = "ServicePrincipal"
  role_definition_id = azurerm_role_definition.access[each.key].role_definition_resource_id
  condition_version  = each.key == "attest" ? "2.0" : null
  condition          = each.key == "attest" ? local.read_condition : null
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
