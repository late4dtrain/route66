mock_provider "azurerm" {}

variables {
  subscription_id = "00000000-0000-0000-0000-000000000001"
  tenant_id       = "00000000-0000-0000-0000-000000000002"
  identity_group  = "identity-control"
  test_group      = "rg-test"
  deployment      = "ci-34-1"
  candidate       = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  location        = "westeurope"
  owner_id        = "52351969"
  repository_id   = "889549186"
  trusted_ref     = "refs/heads/main"
}

run "prepare_has_no_trust_or_grants" {
  command = plan

  assert {
    condition     = length(azurerm_user_assigned_identity.run) == 6 && length(azurerm_role_assignment.run) == 0 && length(azurerm_federated_identity_credential.run) == 0
    error_message = "Preparation must not enable sign-in or grant access."
  }
}

run "activate_only_on_exact_targets" {
  command = plan
  variables { enable_grants = true }
  assert {
    condition = length(azurerm_role_assignment.run) == 4 && length(azurerm_federated_identity_credential.run) == 6 && alltrue([
      for identity in azurerm_federated_identity_credential.run : identity.subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main" && identity.issuer == "https://token.actions.githubusercontent.com"
      ]) && alltrue([
      for name, role in azurerm_role_assignment.run : role.scope == (name == "tables" ? local.storage : local.bus)
    ]) && azurerm_role_assignment.run["sender"].role_definition_name == "Azure Service Bus Data Sender" && azurerm_role_assignment.run["receiver"].role_definition_name == "Azure Service Bus Data Receiver"
    error_message = "Unexpected federation, identity or grant scope."
  }
}

run "reject_shared_boundary" {
  command = plan
  variables { identity_group = "RG-TEST" }
  expect_failures = [azurerm_user_assigned_identity.run]
}

run "reject_replaced_owner" {
  command = plan
  variables { owner_id = "52351970" }
  expect_failures = [var.owner_id]
}

run "reject_replaced_repository" {
  command = plan
  variables { repository_id = "889549187" }
  expect_failures = [var.repository_id]
}

run "reject_pr" {
  command = plan
  variables { trusted_ref = "refs/pull/34/merge" }
  expect_failures = [var.trusted_ref]
}

run "reject_wildcard" {
  command = plan
  variables { trusted_ref = "refs/tags/v*" }
  expect_failures = [var.trusted_ref]
}

run "tag_has_distinct_trust" {
  command = plan
  variables {
    trusted_ref   = "refs/tags/v1.0.0-pre"
    enable_grants = true
  }
  assert {
    condition     = azurerm_federated_identity_credential.run["sql_schema"].subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/tags/v1.0.0-pre"
    error_message = "Use the precise approved tag."
  }
}
