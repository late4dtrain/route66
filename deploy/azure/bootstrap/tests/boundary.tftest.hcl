mock_provider "azurerm" {}

variables {
  subscription_id = "00000000-0000-0000-0000-000000000001"
  tenant_id       = "00000000-0000-0000-0000-000000000002"
  identity_group  = "rg-identities"
  test_group      = "rg-test"
  ci_state_group  = "rg-ci-state"
  location        = "westeurope"
}

run "prepare_has_no_trust_or_grants" {
  command = plan
  assert {
    condition = length(azurerm_user_assigned_identity.live) == 3 && alltrue([
      for role, identity in azurerm_user_assigned_identity.live :
      identity.name == "r66-${substr(sha256("late4dtrain/route66:${var.subscription_id}:live"), 0, 20)}-${replace(role, "_", "-")}" &&
      identity.resource_group_name == "rg-identities"
    ])
    error_message = "Use three deterministic reusable identities in the dedicated group."
  }
  assert {
    condition     = length(azurerm_role_assignment.live) == 0 && length(azurerm_role_definition.live) == 0 && length(azurerm_federated_identity_credential.live) == 0
    error_message = "Preparation must not enable sign-in or grant access."
  }
}

run "activate_only_main" {
  command = plan
  variables {
    approved_subjects = ["repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"]
  }
  assert {
    condition = length(azurerm_federated_identity_credential.live) == 3 && alltrue([
      for identity in azurerm_federated_identity_credential.live :
      identity.subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main" &&
      identity.issuer == "https://token.actions.githubusercontent.com" &&
      one(identity.audience) == "api://AzureADTokenExchange"
    ])
    error_message = "Only the approved immutable main subject may federate."
  }
  assert {
    condition = toset(keys(azurerm_role_assignment.live)) == toset(["bus", "bus_admin", "tables"]) && alltrue([
      for role in azurerm_role_assignment.live : role.scope == "/subscriptions/${var.subscription_id}/resourceGroups/rg-test" && role.principal_type == "ServicePrincipal"
      ]) && length(azurerm_role_definition.live) == 3 && alltrue([
      for role in azurerm_role_definition.live : role.scope == local.scope && one(role.assignable_scopes) == local.scope
    ])
    error_message = "SQL uses contained rights. Service Bus and Tables are limited to the disposable group."
  }
  assert {
    condition = alltrue([
      for name in ["bus", "bus_admin"] : length(one(azurerm_role_definition.live[name].permissions).actions) == 0
      ]) && toset(one(azurerm_role_definition.live["bus"].permissions).data_actions) == toset([
      "Microsoft.ServiceBus/namespaces/messages/receive/action", "Microsoft.ServiceBus/namespaces/messages/send/action"
      ]) && one(one(azurerm_role_definition.live["bus_admin"].permissions).data_actions) == "Microsoft.ServiceBus/*" && toset(one(azurerm_role_definition.live["bus_admin"].permissions).not_data_actions) == toset([
      "Microsoft.ServiceBus/namespaces/generateUserDelegationKey/action", "Microsoft.ServiceBus/namespaces/revokeUserDelegationKeys/action"
    ])
    error_message = "No ARM rights or delegation key operations for the Service Bus clients."
  }
  assert {
    condition = toset(one(azurerm_role_definition.live["tables"].permissions).actions) == toset([
      for verb in ["read", "write", "delete"] : "Microsoft.Storage/storageAccounts/tableServices/tables/${verb}"
      ]) && toset(one(azurerm_role_definition.live["tables"].permissions).data_actions) == toset([
      for verb in ["read", "write", "delete", "add/action", "update/action"] : "Microsoft.Storage/storageAccounts/tableServices/tables/entities/${verb}"
    ])
    error_message = "Grant only table and entity operations. No blob or account permissions."
  }
}

run "add_release_without_extra_rbac" {
  command = plan
  variables {
    approved_subjects = [
      "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main",
      "repo:late4dtrain@52351969/route66@889549186:environment:azure-release",
    ]
  }
  assert {
    condition = length(azurerm_role_assignment.live) == 3 && length(azurerm_federated_identity_credential.live) == 6 && alltrue([
      for role in local.roles :
      azurerm_federated_identity_credential.live["release-${role}"].subject == "repo:late4dtrain@52351969/route66@889549186:environment:azure-release" &&
      azurerm_federated_identity_credential.live["main-${role}"].subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
    ])
    error_message = "Use separate exact release and main federations and reuse the limited assignments."
  }
}

run "reject_shared_boundary" {
  command = plan
  variables { identity_group = "RG-TEST" }
  expect_failures = [var.test_group]
}

run "reject_state_collisions" {
  command = plan
  variables { identity_group = "RG-CI-STATE" }
  expect_failures = [var.test_group]
}

run "reject_unverified_release_only" {
  command = plan
  variables { approved_subjects = ["repo:late4dtrain@52351969/route66@889549186:environment:azure-release"] }
  expect_failures = [var.approved_subjects]
}

run "reject_multiple_extra_trusts" {
  command = plan
  variables {
    approved_subjects = [
      "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main",
      "repo:late4dtrain@52351969/route66@889549186:ref:refs/tags/v*",
      "repo:late4dtrain@52351969/route66@889549186:environment:nuget",
    ]
  }
  expect_failures = [var.approved_subjects]
}

run "reject_changed_repository" {
  command = plan
  variables { approved_subjects = ["repo:late4dtrain@52351969/route66@889549187:ref:refs/heads/main"] }
  expect_failures = [var.approved_subjects]
}

run "reject_test_group_in_ci_state" {
  command = plan
  variables { test_group = "RG-CI-STATE" }
  expect_failures = [var.test_group]
}
