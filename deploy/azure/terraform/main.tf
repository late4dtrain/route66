# What the integration tests need in Azure: a Service Bus namespace for the transport's tests and a storage account for the
# Azure Tables saga store's tests. Everything lives in its own resource group, created and destroyed with each run.

resource "random_string" "suffix" {
  length  = 6
  lower   = true
  upper   = false
  numeric = true
  special = false
}

locals {
  name = "${var.name_prefix}-${random_string.suffix.result}"

  tags = merge(var.tags, {
    purpose = "route66-integration-tests"
    run     = var.run_id
  })
}

resource "azurerm_resource_group" "tests" {
  name     = local.name
  location = var.location
  tags     = local.tags
}

# Standard, because topics and subscriptions need it. The tests create their own queues and topics, with
# EnsureCreated(), and delete them afterwards.
resource "azurerm_servicebus_namespace" "tests" {
  name                = local.name
  resource_group_name = azurerm_resource_group.tests.name
  location            = azurerm_resource_group.tests.location
  sku                 = "Standard"
  minimum_tls_version = "1.2"
  local_auth_enabled  = true
  tags                = local.tags
}

# Manage, as well as Send and Listen, so that EnsureCreated() can create queues, topics and subscriptions.
resource "azurerm_servicebus_namespace_authorization_rule" "tests" {
  name         = "route66-tests"
  namespace_id = azurerm_servicebus_namespace.tests.id
  listen       = true
  send         = true
  manage       = true
}

resource "azurerm_storage_account" "tests" {
  name                            = "${replace(var.name_prefix, "-", "")}${random_string.suffix.result}"
  resource_group_name             = azurerm_resource_group.tests.name
  location                        = azurerm_resource_group.tests.location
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
