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
  subscription_id = "11111111-1111-1111-1111-111111111111"
  resource_group  = "rg-tests"
  location        = "westeurope"
  deployment_id   = "ci-123-1"
  release         = "manual"
  revision        = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  created_at      = "2026-12-01T10:00:00Z"
  expires_at      = "2026-12-01T12:00:00Z"
}

run "targets_match_the_run_record" {
  command = plan

  assert {
    condition = (
      output.servicebus_namespace == "route66-sb-manual-a687a097b387d0443141.servicebus.windows.net" &&
      output.tables_endpoint == "https://r66ta687a097b387d0443141.table.core.windows.net" &&
      output.aci_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.ContainerInstance/containerGroups/route66-aci-manual-a687a097b387d0443141" &&
      output.servicebus_namespace_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.ServiceBus/namespaces/${azapi_resource.namespace.name}" &&
      output.storage_account_id == "${data.azurerm_resource_group.tests.id}/providers/Microsoft.Storage/storageAccounts/${azapi_resource.storage.name}"
    )
    error_message = "All targets must match the trusted Python inventory."
  }

  assert {
    condition = (
      azapi_resource.namespace.tags == azapi_resource.storage.tags &&
      azapi_resource.namespace.tags == tomap({
        project    = "route66"
        purpose    = "route66-integration-tests"
        run        = var.deployment_id
        release    = var.release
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
      !azapi_resource.storage.body.properties.allowBlobPublicAccess
    )
    error_message = "Only Entra authentication is allowed."
  }
}

run "prerelease_matches_the_trusted_inventory" {
  command = plan
  variables {
    release = "v0.0.1-pre.1"
  }
  assert {
    condition = (
      output.servicebus_namespace == "route66-sb-v0-0-1-pre-1-2387bd7c7a12d3a0aba7.servicebus.windows.net" &&
      output.tables_endpoint == "https://r66t2387bd7c7a12d3a0aba7.table.core.windows.net" &&
      endswith(output.aci_id, "/route66-aci-v0-0-1-pre-1-2387bd7c7a12d3a0aba7") &&
      azapi_resource.storage.tags.release == var.release
    )
    error_message = "The original release must bind every name and tag."
  }
}

run "stable_release" {
  command = plan
  variables {
    release = "v1.0.0"
  }
  assert {
    condition     = azapi_resource.namespace.name == "route66-sb-v1-0-0-c29686dc4034663581c3"
    error_message = "The sample stable version must match the trusted inventory."
  }
}

run "abbreviated_label_retains_exact_release" {
  command = plan
  variables {
    release = "v1.2.3-a--B----.Long-PRERELEASE.1"
  }
  assert {
    condition = (
      azapi_resource.namespace.name == "route66-sb-v1-2-3-a-b-long-pr-4f9d2ad2339ea0bbd719" &&
      length(azapi_resource.namespace.name) == 50 &&
      azapi_resource.namespace.tags.release == var.release
    )
    error_message = "Shorten only the readable label. Preserve the full tag in the hash and resource tags."
  }
}

run "invalid_release" {
  command = plan
  variables {
    release = "v1.2.3-pre.01"
  }
  expect_failures = [var.release]
}

run "invalid_assembly_version" {
  command = plan
  variables {
    release = "v65535.0.0"
  }
  expect_failures = [var.release]
}

run "oversize_azure_tag" {
  command = plan
  variables {
    release = "v1.2.3-${join("", [for i in range(250) : "x"])}"
  }
  expect_failures = [var.release]
}

run "wrong_group" {
  command = plan
  variables {
    resource_group = "rg-other"
  }
  expect_failures = [data.azurerm_resource_group.tests]
}

run "workload_region_is_independent_of_group_metadata" {
  command = plan
  variables {
    location = "uksouth"
  }
  assert {
    condition = (
      data.azurerm_resource_group.tests.location == "westeurope" &&
      azapi_resource.namespace.location == var.location &&
      azapi_resource.storage.location == var.location &&
      azapi_resource.namespace.parent_id == data.azurerm_resource_group.tests.id &&
      azapi_resource.storage.parent_id == data.azurerm_resource_group.tests.id
    )
    error_message = "Place all temporary services in the requested region inside the approved group."
  }
}

run "invalid_workload_region" {
  command = plan
  variables {
    location = "UK South"
  }
  expect_failures = [var.location]
}

run "excessive_lifetime" {
  command = plan
  variables {
    expires_at = "2026-12-01T12:00:01Z"
  }
  expect_failures = [var.expires_at]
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
      output.aci_id == run.targets_match_the_run_record.aci_id
    )
    error_message = "Mock apply must retain the approved targets, parent and authentication settings."
  }
}
