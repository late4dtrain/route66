output "resource_group_name" {
  description = "The resource group holding everything; deleting it removes the lot."
  value       = azurerm_resource_group.tests.name
}

output "servicebus_namespace_name" {
  description = "The Service Bus namespace."
  value       = azurerm_servicebus_namespace.tests.name
}

output "servicebus_connection_string" {
  description = "Connection string with Manage, Send and Listen, for ROUTE66_SERVICEBUS_CONNECTION_STRING."
  value       = azurerm_servicebus_namespace_authorization_rule.tests.primary_connection_string
  sensitive   = true
}

output "storage_account_name" {
  description = "The storage account for the Azure Tables saga store tests."
  value       = azurerm_storage_account.tests.name
}

output "storage_connection_string" {
  description = "The storage account's connection string, for ROUTE66_AZURE_TABLES_CONNECTION_STRING."
  value       = azurerm_storage_account.tests.primary_connection_string
  sensitive   = true
}
