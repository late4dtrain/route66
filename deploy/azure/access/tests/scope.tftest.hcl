mock_provider "azurerm" {}

variables {
  tenant_id         = "00000000-0000-0000-0000-000000000001"
  subscription_id   = "00000000-0000-0000-0000-000000000002"
  main_client_id    = "00000000-0000-0000-0000-000000000003"
  main_principal_id = "00000000-0000-0000-0000-000000000004"
  owner_id          = "52351969"
  repository_id     = "889549186"
  trusted_ref       = "refs/heads/main"
  test_group        = "rg-tests"
  identity_group    = "rg-identities"
  ci_state_group    = "rg-state"
}

run "prepare_without_permissions" {
  command = plan
  assert {
    condition     = length(azurerm_role_definition.access) == 0 && length(azurerm_role_assignment.access) == 0 && output.provisioning_access.subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
    error_message = "No access may be granted by default."
  }
}

run "only_the_disposable_group" {
  command = apply
  variables {
    enable_nonproduction_grants = true
    approved_subject            = "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
  }

  assert {
    condition = length(azurerm_role_assignment.access) == 1 && alltrue([
      for grant in azurerm_role_assignment.access : grant.principal_type == "ServicePrincipal" && grant.principal_id == var.main_principal_id
    ]) && azurerm_role_assignment.access["provision"].scope == "/subscriptions/${var.subscription_id}/resourceGroups/rg-tests"
    error_message = "Only the test group may receive a provisioning assignment."
  }
  assert {
    condition = length(azurerm_role_definition.access) == 1 && alltrue([
      for role in azurerm_role_definition.access : length(role.assignable_scopes) == 1 && contains(role.assignable_scopes, role.scope)
      ]) && try(length(one(azurerm_role_definition.access["provision"].permissions).data_actions), 0) == 0 && alltrue([
      for action in one(azurerm_role_definition.access["provision"].permissions).actions :
      can(regex("^Microsoft[.](Authorization/(roleDefinitions|roleAssignments)/read|Resources/subscriptions/resourceGroups/(resources/)?read|(Storage/storageAccounts|ServiceBus/namespaces|Sql/servers(/firewallRules|/databases)?)/(read|write|delete)|Sql/servers/(administrators|azureADOnlyAuthentications|sqlVulnerabilityAssessments|connectionPolicies)/(read|write)|Sql/servers/(restorableDroppedDatabases|databases/(backup(Long|Short)TermRetentionPolicies|geoBackupPolicies|securityAlertPolicies|transparentDataEncryption))/read)$", action))
    ])
    error_message = "Unexpected management permission or assignable scope."
  }
  assert {
    condition = alltrue([
      for permission in ["Microsoft.Authorization/roleDefinitions/read", "Microsoft.Authorization/roleAssignments/read"] :
      contains(one(azurerm_role_definition.access["provision"].permissions).actions, permission)
    ])
    error_message = "Admission requires read-only role inventory in the disposable group."
  }
}

run "revoke" {
  command = apply
  assert {
    condition     = length(output.provisioning_access.assignments) == 0 && length(azurerm_role_definition.access) == 0
    error_message = "The original state must release the provisioning role."
  }
}

run "exact_release_identity" {
  command = plan
  variables {
    enable_nonproduction_grants = true
    trusted_ref                 = "environment:azure-release"
    approved_subject            = "repo:late4dtrain@52351969/route66@889549186:environment:azure-release"
    release_client_id           = "00000000-0000-0000-0000-000000000005"
    release_principal_id        = "00000000-0000-0000-0000-000000000006"
  }
  assert {
    condition     = output.provisioning_access.client == var.release_client_id && alltrue([for grant in azurerm_role_assignment.access : grant.principal_id == var.release_principal_id])
    error_message = "Never use the main identity for tags."
  }
}

run "reject_unapproved_subject" {
  command = plan
  variables {
    enable_nonproduction_grants = true
    approved_subject            = "repo:late4dtrain/route66:ref:refs/heads/main"
  }
  expect_failures = [var.enable_nonproduction_grants]
}

run "reject_reused_identity" {
  command = plan
  variables {
    trusted_ref          = "environment:azure-release"
    release_client_id    = "00000000-0000-0000-0000-000000000005"
    release_principal_id = "00000000-0000-0000-0000-000000000004"
  }
  expect_failures = [var.main_client_id]
}

run "reject_unknown_owner" {
  command = plan
  variables { owner_id = "*" }
  expect_failures = [var.main_client_id]
}

run "reject_wildcard" {
  command = plan
  variables { trusted_ref = "refs/tags/v*" }
  expect_failures = [var.trusted_ref]
}

run "reject_pr" {
  command = plan
  variables { trusted_ref = "refs/pull/34/merge" }
  expect_failures = [var.trusted_ref]
}

run "reject_tag" {
  command = plan
  variables { trusted_ref = "refs/tags/v1.0.0" }
  expect_failures = [var.trusted_ref]
}

run "reject_missing_release_identity" {
  command = plan
  variables { trusted_ref = "environment:azure-release" }
  expect_failures = [var.main_client_id]
}

run "reject_control_group" {
  command = plan
  variables { test_group = "RG-IDENTITIES" }
  expect_failures = [var.test_group]
}

run "reject_changed_owner_with_matching_subject" {
  command = plan
  variables {
    enable_nonproduction_grants = true
    owner_id                    = "52351970"
    approved_subject            = "repo:late4dtrain@52351970/route66@889549186:ref:refs/heads/main"
  }
  expect_failures = [var.main_client_id]
}

run "reject_recreated_repository" {
  command = plan
  variables { repository_id = "889549187" }
  expect_failures = [var.main_client_id]
}

run "reject_identity_group_in_ci_state" {
  command = plan
  variables { identity_group = "RG-STATE" }
  expect_failures = [var.test_group]
}

run "reject_test_group_in_ci_state" {
  command = plan
  variables { test_group = "RG-STATE" }
  expect_failures = [var.test_group]
}
