# Exercise the real root and pinned provider schema without credentials, state or Azure calls.
mock_provider "azurerm" {
  mock_data "azurerm_resource_group" {
    defaults = {
      id       = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-tests"
      location = "westeurope"
    }
  }
}

mock_provider "azapi" {}

variables {
  tenant_id       = "22222222-2222-2222-2222-222222222222"
  sql_admin_id    = "33333333-3333-3333-3333-333333333333"
  sql_admin_login = "test-administrator"
  sql_setup_ipv4  = "8.8.8.8"
  sql_test_ipv4   = "9.9.9.9"
  subscription_id = "11111111-1111-1111-1111-111111111111"
  resource_group  = "rg-tests"
  location        = "westeurope"
  deployment_id   = "ci-123-1"
  pr_number       = "17"
  revision        = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  created_at      = "2026-12-01T10:00:00Z"
  expires_at      = "2026-12-01T12:00:00Z"
}

run "targets_match_the_run_record" {
  command = plan

  assert {
    condition = (
      output.servicebus_namespace == "route66-tests-f0898d5f8942b9af1cab.servicebus.windows.net" &&
      output.tables_endpoint == "https://r66tf0898d5f8942b9af1cab.table.core.windows.net" &&
      output.sql_server == "route66-sql-f0898d5f8942b9af1cab.database.windows.net" &&
      output.sql_database == "route66_tests" &&
      output.sql_database_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.Sql/servers/route66-sql-f0898d5f8942b9af1cab/databases/route66_tests" &&
      output.servicebus_namespace_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.ServiceBus/namespaces/${azapi_resource.namespace.name}" &&
      output.storage_account_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.Storage/storageAccounts/${azapi_resource.storage.name}"
    )
    error_message = "All targets must match the trusted Python inventory."
  }

  assert {
    condition = (
      azapi_resource.namespace.tags == azapi_resource.storage.tags &&
      azapi_resource.namespace.tags == azurerm_mssql_server.tests.tags &&
      azapi_resource.namespace.tags == azurerm_mssql_database.tests.tags &&
      azapi_resource.namespace.tags == tomap({
        project    = "route66"
        purpose    = "route66-integration-tests"
        run        = var.deployment_id
        pr         = var.pr_number
        revision   = var.revision
        created_at = var.created_at
        expires_at = var.expires_at
      })
    )
    error_message = "All taggable resources must have their original ownership tags."
  }

  assert {
    condition = (
      azapi_resource.namespace.body.properties.disableLocalAuth &&
      !azapi_resource.storage.body.properties.allowSharedKeyAccess &&
      !azapi_resource.storage.body.properties.allowBlobPublicAccess &&
      azurerm_mssql_server.tests.azuread_administrator[0].azuread_authentication_only &&
      azurerm_mssql_server.tests.azuread_administrator[0].object_id == var.sql_admin_id &&
      azurerm_mssql_server.tests.administrator_login_password == null &&
      azurerm_mssql_database.tests.server_id == output.sql_server_id &&
      azurerm_mssql_database.tests.sku_name == "Basic" &&
      azurerm_mssql_database.tests.max_size_gb == 2
    )
    error_message = "Only approved Entra resources and the test tier are allowed."
  }

  assert {
    condition = (
      azurerm_mssql_firewall_rule.setup.server_id == output.sql_server_id &&
      azurerm_mssql_firewall_rule.test.server_id == output.sql_server_id &&
      azurerm_mssql_firewall_rule.setup.start_ip_address == var.sql_setup_ipv4 &&
      azurerm_mssql_firewall_rule.setup.end_ip_address == var.sql_setup_ipv4 &&
      azurerm_mssql_firewall_rule.test.start_ip_address == var.sql_test_ipv4 &&
      azurerm_mssql_firewall_rule.test.end_ip_address == var.sql_test_ipv4
    )
    error_message = "Only the two approved egress addresses are allowed."
  }
}

run "wrong_group" {
  command = plan
  variables {
    resource_group = "rg-other"
  }
  expect_failures = [data.azurerm_resource_group.tests]
}

run "wrong_region" {
  command = plan
  variables {
    location = "eastus"
  }
  expect_failures = [data.azurerm_resource_group.tests]
}

run "excessive_lifetime" {
  command = plan
  variables {
    expires_at = "2026-12-01T12:00:01Z"
  }
  expect_failures = [var.expires_at]
}

run "all_azure" {
  command = plan
  variables {
    sql_setup_ipv4 = "0.0.0.0"
  }
  expect_failures = [var.sql_setup_ipv4]
}

run "subnet" {
  command = plan
  variables {
    sql_test_ipv4 = "8.8.8.0/24"
  }
  expect_failures = [var.sql_test_ipv4]
}

run "internal" {
  command = plan
  variables {
    sql_setup_ipv4 = "10.1.2.3"
  }
  expect_failures = [var.sql_setup_ipv4]
}

run "empty_admin" {
  command = plan
  variables {
    sql_admin_id = "00000000-0000-0000-0000-000000000000"
  }
  expect_failures = [var.sql_admin_id]
}

run "invalid_deployment" {
  command = plan
  variables {
    deployment_id = "ci-manual"
  }
  expect_failures = [var.deployment_id]
}

# Exercise the dependency graph through mock apply and Terraform test teardown.
# Real ARM operations and absence of ListKeys calls still require the approved trial.
run "isolated_mock_apply" {
  command = apply
  assert {
    condition = (
      azapi_resource.namespace.response_export_values[0] == "id" &&
      azapi_resource.storage.response_export_values[0] == "id" &&
      output.servicebus_namespace_id == run.targets_match_the_run_record.servicebus_namespace_id &&
      output.storage_account_id == run.targets_match_the_run_record.storage_account_id &&
      output.sql_database_id == run.targets_match_the_run_record.sql_database_id &&
      azurerm_mssql_database.tests.server_id == run.targets_match_the_run_record.sql_server_id &&
      azurerm_mssql_server.tests.azuread_administrator[0].azuread_authentication_only
    )
    error_message = "Mock apply must retain the approved targets, parent and authentication settings."
  }
}
