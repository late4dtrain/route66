locals {
  # The trusted coordinator records these same IDs before apply, even if state is never written.
  suffix         = substr(sha256("late4dtrain/route66:${var.subscription_id}:${var.deployment_id}"), 0, 20)
  namespace_name = "route66-tests-${local.suffix}"
  group_id       = "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group}"
  tags = {
    project    = "route66"
    purpose    = "route66-integration-tests"
    run        = var.deployment_id
    pr         = var.pr_number
    revision   = var.revision
    created_at = var.created_at
    expires_at = var.expires_at
  }
}

# This dedicated RBAC scope is provisioned outside the lifecycle of test resources.
data "azurerm_resource_group" "tests" {
  name = var.resource_group

  lifecycle {
    postcondition {
      condition     = lower(self.id) == lower(local.group_id) && self.location == var.location
      error_message = "Test resource group or region does not match the approved scope."
    }
  }
}

# Standard, because topics and subscriptions need it. The tests create their own queues and topics, with
# EnsureCreated(), and delete them afterwards.
resource "azurerm_servicebus_namespace" "tests" {
  name                = local.namespace_name
  resource_group_name = data.azurerm_resource_group.tests.name
  location            = data.azurerm_resource_group.tests.location
  sku                 = "Standard"
  minimum_tls_version = "1.2"
  local_auth_enabled  = true
  tags                = local.tags
}

# Manage, as well as Send and Listen, so that EnsureCreated() can create queues, topics and subscriptions.
resource "azurerm_servicebus_namespace_authorization_rule" "tests" {
  name = "route66-tests"
  # The exact parent ID must be known when checking the saved plan, before the namespace exists.
  namespace_id = "${local.group_id}/providers/Microsoft.ServiceBus/namespaces/${local.namespace_name}"
  depends_on   = [azurerm_servicebus_namespace.tests]
  listen       = true
  send         = true
  manage       = true
}

resource "azurerm_storage_account" "tests" {
  name                            = "r66t${local.suffix}"
  resource_group_name             = data.azurerm_resource_group.tests.name
  location                        = data.azurerm_resource_group.tests.location
  account_kind                    = "StorageV2"
  account_tier                    = "Standard"
  account_replication_type        = "LRS"
  min_tls_version                 = "TLS1_2"
  https_traffic_only_enabled      = true
  allow_nested_items_to_be_public = false

  # The saga store's tests connect with the account's connection string.
  shared_access_key_enabled = true

  tags = local.tags
}
