# One independently administered baseline. GitHub can neither apply this root
# nor change an identity, federation, role definition or assignment.
variable "subscription_id" { type = string }
variable "tenant_id" {
  type = string
  validation {
    condition = var.subscription_id != var.tenant_id && alltrue([
      for id in [var.subscription_id, var.tenant_id] :
      can(regex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", id)) && id != "00000000-0000-0000-0000-000000000000"
    ])
    error_message = "Use distinct, nonzero lowercase subscription and tenant IDs."
  }
}
variable "location" {
  type = string
  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,30}$", var.location))
    error_message = "Specify the approved Azure region."
  }
}
variable "identity_group" { type = string }
variable "ci_state_group" { type = string }
variable "test_group" {
  type = string
  validation {
    condition = length(distinct([for group in concat(local.other_groups, [var.test_group]) : lower(group)])) == 3 && alltrue([
      for group in concat(local.other_groups, [var.test_group]) : can(regex("^[-a-zA-Z0-9_().]{1,90}$", group)) && !endswith(group, ".")
    ])
    error_message = "Keep workload and identity groups separate from each other and the CI state group."
  }
}
variable "approved_subjects" {
  type     = set(string)
  default  = []
  nullable = false
  validation {
    condition = length(var.approved_subjects) == 0 || (
      contains(var.approved_subjects, local.subjects.main) &&
      length(setsubtract(var.approved_subjects, values(local.subjects))) == 0
    )
    error_message = "Approve the verified immutable main subject first. Only the exact azure-release environment may be added."
  }
}

locals {
  other_groups = [var.identity_group, var.ci_state_group]
  roles        = toset(["sql_setup", "sql_schema", "sql_runtime", "bus_admin", "bus", "tables"])
  suffix       = substr(sha256("late4dtrain/route66:${var.subscription_id}:live"), 0, 20)
  scope        = "/subscriptions/${var.subscription_id}/resourceGroups/${var.test_group}"
  subjects = {
    main    = "repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main"
    release = "repo:late4dtrain@52351969/route66@889549186:environment:azure-release"
  }
  credentials = merge([
    for name, subject in local.subjects : {
      for role in local.roles : "${name}-${role}" => { role = role, name = name, subject = subject }
      if contains(var.approved_subjects, subject)
    }
  ]...)

  # Keep this fixed inventory in sync with build/bootstrap_controller.py.
  # ServiceBusAdministrationClient uses the data endpoint. Never grant the
  # Azure Service Bus Data Owner role, which includes ARM management actions.
  table = "Microsoft.Storage/storageAccounts/tableServices/tables"
  permissions = {
    bus = {
      actions = []
      data = [
        "Microsoft.ServiceBus/namespaces/messages/send/action",
        "Microsoft.ServiceBus/namespaces/messages/receive/action",
      ]
      excluded = []
    }
    bus_admin = {
      actions = []
      data    = ["Microsoft.ServiceBus/*"]
      excluded = [
        "Microsoft.ServiceBus/namespaces/generateUserDelegationKey/action",
        "Microsoft.ServiceBus/namespaces/revokeUserDelegationKeys/action",
      ]
    }
    tables = {
      actions  = [for verb in ["read", "write", "delete"] : "${local.table}/${verb}"]
      data     = [for verb in ["read", "write", "delete", "add/action", "update/action"] : "${local.table}/entities/${verb}"]
      excluded = []
    }
  }
  grants = { for name, role in local.permissions : name => role if length(var.approved_subjects) > 0 }
}

resource "azurerm_user_assigned_identity" "live" {
  for_each            = local.roles
  name                = "r66-${local.suffix}-${replace(each.key, "_", "-")}"
  resource_group_name = var.identity_group
  location            = var.location
  tags                = { project = "route66", purpose = "live-tests", role = each.key }
}

resource "azurerm_federated_identity_credential" "live" {
  for_each                  = local.credentials
  name                      = "github-${each.value.name}"
  user_assigned_identity_id = azurerm_user_assigned_identity.live[each.value.role].id
  issuer                    = "https://token.actions.githubusercontent.com"
  audience                  = ["api://AzureADTokenExchange"]
  subject                   = each.value.subject
}

resource "azurerm_role_definition" "live" {
  for_each           = local.grants
  name               = "Route66 live ${each.key} ${local.suffix}"
  role_definition_id = uuidv5("url", "route66/live/${lower(local.scope)}/${each.key}")
  scope              = local.scope
  assignable_scopes  = [local.scope]

  permissions {
    actions          = each.value.actions
    data_actions     = each.value.data
    not_data_actions = each.value.excluded
  }
}

resource "azurerm_role_assignment" "live" {
  for_each                         = local.grants
  name                             = uuidv5("url", "route66/live/${lower(local.scope)}/${each.key}/${azurerm_user_assigned_identity.live[each.key].principal_id}")
  scope                            = local.scope
  role_definition_id               = azurerm_role_definition.live[each.key].role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.live[each.key].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "identities" {
  sensitive = true
  value = { for role, mi in azurerm_user_assigned_identity.live : role => {
    name      = mi.name
    client    = mi.client_id
    principal = mi.principal_id
  } }
}
