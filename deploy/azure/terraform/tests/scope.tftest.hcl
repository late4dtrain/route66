# Exercise the real root and pinned provider schema without credentials, state or Azure calls.
mock_provider "azurerm" {
  mock_data "azurerm_resource_group" {
    defaults = {
      id       = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-tests"
      location = "westeurope"
    }
  }
}

variables {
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
      output.resource_group_name == "rg-tests" &&
      output.servicebus_namespace_name == "route66-tests-f0898d5f8942b9af1cab" &&
      output.storage_account_name == "r66tf0898d5f8942b9af1cab" &&
      azurerm_servicebus_namespace_authorization_rule.tests.namespace_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.ServiceBus/namespaces/${output.servicebus_namespace_name}"
    )
    error_message = "All resource targets must be known at plan time and match the trusted Python guard."
  }

  assert {
    condition = (
      azurerm_servicebus_namespace.tests.tags == azurerm_storage_account.tests.tags &&
      azurerm_storage_account.tests.tags == tomap({
        project    = "route66"
        purpose    = "route66-integration-tests"
        run        = var.deployment_id
        pr         = var.pr_number
        revision   = var.revision
        created_at = var.created_at
        expires_at = var.expires_at
      })
    )
    error_message = "Both temporary resources must have all the recorded ownership tags."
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
