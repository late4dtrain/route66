# A distinct deployment-specific identity set. The operator owns this root, its
# lock, state and attestation storage. No identity in this module controls grants.
variable "subscription_id" {
  type = string
  validation {
    condition     = can(regex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", var.subscription_id))
    error_message = "Supply a lowercase subscription UUID."
  }
}
variable "tenant_id" {
  type = string
  validation {
    condition     = can(regex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", var.tenant_id))
    error_message = "Supply the independently approved directory UUID."
  }
}
variable "location" { type = string }
variable "identity_group" {
  type = string
  validation {
    condition     = can(regex("^[-a-zA-Z0-9_().]{1,90}$", var.identity_group))
    error_message = "Specify a dedicated administrator-owned identity resource group."
  }
}
variable "test_group" {
  type = string
  validation {
    condition     = can(regex("^[-a-zA-Z0-9_().]{1,90}$", var.test_group))
    error_message = "Specify the existing isolated test group."
  }
}
variable "deployment" {
  type = string
  validation {
    condition     = can(regex("^ci-[1-9][0-9]{0,19}-[1-9][0-9]{0,19}$", var.deployment))
    error_message = "A single reviewed deployment ID is required."
  }
}
variable "candidate" {
  type = string
  validation {
    condition     = can(regex("^[a-f0-9]{40}$", var.candidate))
    error_message = "Specify the reviewed candidate SHA."
  }
}
variable "owner_id" {
  type = string
  validation {
    condition     = can(regex("^[1-9][0-9]{0,19}$", var.owner_id))
    error_message = "Specify the immutable owner ID."
  }
}
variable "repository_id" {
  type = string
  validation {
    condition     = can(regex("^[1-9][0-9]{0,19}$", var.repository_id))
    error_message = "Specify the immutable repository ID."
  }
}
variable "trusted_ref" {
  type = string
  validation {
    condition     = var.trusted_ref == "refs/heads/main" || can(regex("^refs/tags/v[0-9]+\\.[0-9]+\\.[0-9]+(-[0-9A-Za-z.-]+)?$", var.trusted_ref))
    error_message = "Approve one exact main or release subject."
  }
}
variable "enable_grants" {
  type    = bool
  default = false
}

locals {
  roles   = toset(["sql_setup", "sql_schema", "sql_runtime", "bus_admin", "bus", "tables"])
  suffix  = substr(sha256("late4dtrain/route66:${var.subscription_id}:${var.deployment}"), 0, 20)
  subject = "repo:late4dtrain@${var.owner_id}/route66@${var.repository_id}:ref:${var.trusted_ref}"
  parent  = "/subscriptions/${var.subscription_id}/resourceGroups/${var.test_group}/providers"
  bus     = "${local.parent}/Microsoft.ServiceBus/namespaces/route66-tests-${local.suffix}"
  storage = "${local.parent}/Microsoft.Storage/storageAccounts/r66t${local.suffix}"
  grants = {
    sender   = { scope = local.bus, role = "Azure Service Bus Data Sender", identity = "bus" }
    receiver = { scope = local.bus, role = "Azure Service Bus Data Receiver", identity = "bus" }
    setup    = { scope = local.bus, role = "Azure Service Bus Data Owner", identity = "bus_admin" }
    tables   = { scope = local.storage, role = "Storage Table Data Contributor", identity = "tables" }
  }
}

resource "azurerm_user_assigned_identity" "run" {
  for_each            = local.roles
  name                = "r66-${local.suffix}-${replace(each.key, "_", "-")}"
  resource_group_name = var.identity_group
  location            = var.location
  tags                = { project = "route66", run = var.deployment, revision = var.candidate }

  lifecycle {
    precondition {
      condition     = lower(var.test_group) != lower(var.identity_group)
      error_message = "Bootstrap must be outside the disposable resource group."
    }
  }
}

resource "azurerm_federated_identity_credential" "run" {
  for_each                  = var.enable_grants ? local.roles : toset([])
  name                      = "github"
  user_assigned_identity_id = azurerm_user_assigned_identity.run[each.key].id
  issuer                    = "https://token.actions.githubusercontent.com"
  audience                  = ["api://AzureADTokenExchange"]
  subject                   = local.subject
}

resource "azurerm_role_assignment" "run" {
  for_each                         = var.enable_grants ? local.grants : {}
  name                             = uuidv5("url", "route66/${local.suffix}/${each.key}")
  scope                            = each.value.scope
  role_definition_name             = each.value.role
  principal_id                     = azurerm_user_assigned_identity.run[each.value.identity].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "attestation" {
  value = {
    deployment   = var.deployment
    tenant       = var.tenant_id
    subscription = var.subscription_id
    candidate    = var.candidate
    subject      = local.subject
    phase        = var.enable_grants ? "active" : "prepared"
    identities = { for role, mi in azurerm_user_assigned_identity.run : role => {
      name      = mi.name
      principal = mi.principal_id
      client    = mi.client_id
    } }
    grants = { for key, assignment in azurerm_role_assignment.run : key => assignment.id }
  }
}
