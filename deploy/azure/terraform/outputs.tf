# Resolve all targets at plan time so the saved plan can be checked against
# the reserved inventory. The deployment also verifies actual Azure IDs.
output "servicebus_namespace_id" {
  value = "${local.group_id}/providers/Microsoft.ServiceBus/namespaces/${local.namespace_name}"
}

output "storage_account_id" {
  value = "${local.group_id}/providers/Microsoft.Storage/storageAccounts/${local.storage_name}"
}

output "sql_server_id" {
  value = local.server_id
}

output "sql_database_id" {
  value = "${local.server_id}/databases/${local.database_name}"
}

output "servicebus_namespace" {
  value = "${local.namespace_name}.servicebus.windows.net"
}

output "tables_endpoint" {
  value = "https://${local.storage_name}.table.core.windows.net"
}

output "sql_server" {
  value = "${local.server_name}.database.windows.net"
}

output "sql_database" {
  value = local.database_name
}
