locals {
  # Mirror azure_plan.resource_ids. Child scopes must be known before apply.
  release_label  = trimsuffix(substr(replace(lower(var.release), "/[.-]+/", "-"), 0, 18), "-")
  suffix         = substr(sha256("late4dtrain/route66:${var.subscription_id}:${var.deployment_id}:${var.release}"), 0, 20)
  namespace_name = "route66-sb-${local.release_label}-${local.suffix}"
  storage_name   = "r66t${local.suffix}"
  server_name    = "route66-sql-${local.release_label}-${local.suffix}"
  database_name  = "route66_tests"
  group_id       = "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group}"
  server_id      = "${local.group_id}/providers/Microsoft.Sql/servers/${local.server_name}"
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
      condition     = lower(self.id) == lower(local.group_id) && self.location == var.location
      error_message = "Test resource group or region does not match the approved scope."
    }
  }
}

# AzureRM 5.10.0 reads keys for both resources during refresh. Use ARM resource
# operations only. Do not attach ListKeys permissions or persist response payloads.
resource "azapi_resource" "namespace" {
  type                   = "Microsoft.ServiceBus/namespaces@2024-01-01"
  name                   = local.namespace_name
  parent_id              = local.group_id
  location               = data.azurerm_resource_group.tests.location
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
  location               = data.azurerm_resource_group.tests.location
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

resource "azurerm_mssql_server" "tests" {
  name                          = local.server_name
  resource_group_name           = data.azurerm_resource_group.tests.name
  location                      = data.azurerm_resource_group.tests.location
  version                       = "12.0"
  minimum_tls_version           = "1.2"
  public_network_access_enabled = true
  tags                          = local.tags

  azuread_administrator {
    login_username              = var.sql_admin_login
    object_id                   = var.sql_admin_id
    tenant_id                   = var.tenant_id
    azuread_authentication_only = true
  }
}

resource "azurerm_mssql_database" "tests" {
  name                 = local.database_name
  server_id            = local.server_id
  sku_name             = "Basic"
  max_size_gb          = 2
  storage_account_type = "Local"
  tags                 = local.tags
  depends_on           = [azurerm_mssql_server.tests]
}

# Use the two runners’ observed addresses for this attempt. Neither rule may
# grant access to "all Azure services" or an entire address range.
resource "azurerm_mssql_firewall_rule" "setup" {
  name             = "route66-setup"
  server_id        = local.server_id
  start_ip_address = var.sql_setup_ipv4
  end_ip_address   = var.sql_setup_ipv4
  depends_on       = [azurerm_mssql_server.tests]
}

resource "azurerm_mssql_firewall_rule" "test" {
  name             = "route66-test"
  server_id        = local.server_id
  start_ip_address = var.sql_test_ipv4
  end_ip_address   = var.sql_test_ipv4
  depends_on       = [azurerm_mssql_server.tests]
}
