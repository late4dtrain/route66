mock_provider "azurerm" {}

variables {
  tenant_id                = "00000000-0000-0000-0000-000000000001"
  subscription_id          = "00000000-0000-0000-0000-000000000002"
  main_client_id           = "00000000-0000-0000-0000-000000000003"
  main_principal_id        = "00000000-0000-0000-0000-000000000004"
  owner_id                 = "52351969"
  repository_id            = "889549186"
  trusted_ref              = "refs/heads/main"
  test_group               = "rg-tests"
  identity_group           = "rg-identities"
  attestation_group        = "rg-operator"
  attestation_account      = "operatorstorage"
  attestation_container    = "attestations"
  operator_state_container = "private"
  ci_state_group           = "rg-state"
  ci_state_account         = "cistate"
}

run "prepare_without_permissions" {
  command = plan
  assert {
    condition     = length(azurerm_role_definition.access) == 0 && length(azurerm_role_assignment.access) == 0 && output.provisioning_access.subject == "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
    error_message = "No access may be granted by default."
  }
}

run "only_two_exact_assignments" {
  command = apply
  variables {
    enable_nonproduction_grants = true
    approved_subject            = "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
  }

  assert {
    condition = length(azurerm_role_assignment.access) == 2 && alltrue([
      for grant in azurerm_role_assignment.access : grant.principal_type == "ServicePrincipal" && grant.principal_id == var.main_principal_id
      ]) && azurerm_role_assignment.access["provision"].scope == "/subscriptions/${var.subscription_id}/resourceGroups/rg-tests" && (
      azurerm_role_assignment.access["attest"].scope == "/subscriptions/${var.subscription_id}/resourceGroups/rg-operator/providers/Microsoft.Storage/storageAccounts/operatorstorage/blobServices/default/containers/attestations"
    )
    error_message = "Assignments must be restricted to the exact test group and attestation container."
  }
  assert {
    condition = length(azurerm_role_definition.access) == 2 && alltrue([
      for role in azurerm_role_definition.access : length(role.assignable_scopes) == 1 && contains(role.assignable_scopes, role.scope)
      ]) && length(one(azurerm_role_definition.access["provision"].permissions).data_actions) == 0 && alltrue([
      for action in one(azurerm_role_definition.access["provision"].permissions).actions :
      can(regex("^Microsoft[.](Resources/subscriptions/resourceGroups/(resources/)?read|(Storage/storageAccounts|ServiceBus/namespaces|Sql/servers(/firewallRules|/databases)?)/(read|write|delete)|Sql/servers/(administrators|azureADOnlyAuthentications|sqlVulnerabilityAssessments|connectionPolicies)/(read|write)|Sql/servers/(restorableDroppedDatabases|databases/(backup(Long|Short)TermRetentionPolicies|geoBackupPolicies|securityAlertPolicies|transparentDataEncryption))/read)$", action))
    ])
    error_message = "Unexpected management permission or assignable scope."
  }
  assert {
    condition = (
      length(one(azurerm_role_definition.access["attest"].permissions).actions) == 0 &&
      one(one(azurerm_role_definition.access["attest"].permissions).data_actions) == "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read" &&
      azurerm_role_assignment.access["attest"].condition_version == "2.0" &&
      strcontains(azurerm_role_assignment.access["attest"].condition, "AND NOT SubOperationMatches{'Blob.List'}") &&
      strcontains(azurerm_role_assignment.access["attest"].condition, "StringEquals 'route66/${var.subscription_id}/active.json'") &&
      strcontains(azurerm_role_assignment.access["attest"].condition, "StringLike 'route66/${var.subscription_id}/records/ci-*.json'")
    )
    error_message = "Only the two reviewed attestation paths may be read."
  }
}

run "revoke" {
  command = apply
  assert {
    condition     = length(output.provisioning_access.assignments) == 0 && length(azurerm_role_definition.access) == 0
    error_message = "The original state must release both roles."
  }
}

run "exact_release_identity" {
  command = plan
  variables {
    enable_nonproduction_grants = true
    trusted_ref                 = "refs/tags/v1.0.0-pre.1"
    approved_subject            = "repo:late4dtrain@52351969/route66@889549186:ref:refs/tags/v1.0.0-pre.1"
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
    trusted_ref          = "refs/tags/v1.0.0"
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

run "reject_shared_ci_account" {
  command = plan
  variables { attestation_account = "cistate" }
  expect_failures = [var.test_group]
}

run "reject_private_container" {
  command = plan
  variables { attestation_container = "private" }
  expect_failures = [var.test_group]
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

run "reject_identity_group_in_operator_storage" {
  command = plan
  variables { identity_group = "RG-OPERATOR" }
  expect_failures = [var.test_group]
}
