locals {
  # Mirror azure_plan.resource_ids. Child scopes must be known before apply.
  release_label  = trimsuffix(substr(replace(lower(var.release), "/[.-]+/", "-"), 0, 18), "-")
  suffix         = substr(sha256("late4dtrain/route66:${var.subscription_id}:${var.deployment_id}:${var.release}"), 0, 20)
  namespace_name = "route66-sb-${local.release_label}-${local.suffix}"
  storage_name   = "r66t${local.suffix}"
  aci_name       = "route66-aci-${local.release_label}-${local.suffix}"
  group_id       = "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group}"
  tags = {
    project    = "route66"
    purpose    = "route66-integration-tests"
    run        = var.deployment_id
    release    = var.release
    revision   = var.revision
    created_at = var.created_at
    expires_at = var.expires_at
  }
}

data "azurerm_resource_group" "tests" {
  name = var.resource_group

  lifecycle {
    postcondition {
      condition     = lower(self.id) == lower(local.group_id)
      error_message = "Test resource group does not match the approved scope."
    }
  }
}

# AzureRM 5.10.0 reads keys for both resources during refresh. Use ARM resource
# operations only. Do not attach ListKeys permissions or persist response payloads.
resource "azapi_resource" "namespace" {
  type                   = "Microsoft.ServiceBus/namespaces@2024-01-01"
  name                   = local.namespace_name
  parent_id              = local.group_id
  location               = var.location
  tags                   = local.tags
  response_export_values = ["id"]
  body = {
    sku = { name = "Standard", tier = "Standard" }
    properties = {
      disableLocalAuth  = true
      minimumTlsVersion = "1.2"
    }
  }
}

resource "azapi_resource" "storage" {
  type                   = "Microsoft.Storage/storageAccounts@2023-05-01"
  name                   = local.storage_name
  parent_id              = local.group_id
  location               = var.location
  tags                   = local.tags
  response_export_values = ["id"]
  body = {
    kind = "StorageV2"
    sku  = { name = "Standard_LRS" }
    properties = {
      allowSharedKeyAccess     = false
      allowBlobPublicAccess    = false
      supportsHttpsTrafficOnly = true
      minimumTlsVersion        = "TLS1_2"
    }
  }
}
