locals {
  uuid = "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$"
  # Match build/release.py. NuGet does not distinguish build metadata.
  number     = "(0|[1-9][0-9]*)"
  identifier = "(${local.number}|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)"
  tag        = "^refs/tags/v${local.number}[.]${local.number}[.]${local.number}(-${local.identifier}([.]${local.identifier})*)?$"

  groups         = [var.identity_group, var.attestation_group, var.ci_state_group]
  github_ids     = [var.owner_id, var.repository_id]
  required_ids   = [var.tenant_id, var.subscription_id, var.main_principal_id]
  release_ids    = [var.release_client_id, var.release_principal_id]
  no_release     = var.release_client_id == null && var.release_principal_id == null
  identities     = local.no_release ? local.required_ids : concat(local.required_ids, local.release_ids)
  valid_accounts = alltrue([for account in [var.attestation_account, var.ci_state_account] : can(regex("^[a-z0-9]{3,24}$", account))])
  valid_containers = alltrue([
    for name in [var.attestation_container, var.operator_state_container] :
    can(regex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$", name)) && !strcontains(name, "--")
  ])
}

variable "tenant_id" { type = string }
variable "subscription_id" { type = string }
variable "owner_id" { type = string }
variable "repository_id" { type = string }
variable "trusted_ref" {
  type = string
  validation {
    condition     = var.trusted_ref == "refs/heads/main" || (length(var.trusted_ref) <= 180 && can(regex(local.tag, var.trusted_ref)))
    error_message = "Use the exact main ref or one reviewed version tag."
  }
}

variable "main_principal_id" { type = string }
variable "release_client_id" {
  type    = string
  default = null
}
variable "release_principal_id" {
  type    = string
  default = null
}

variable "identity_group" { type = string }
variable "attestation_group" { type = string }
variable "attestation_account" { type = string }
variable "attestation_container" { type = string }
variable "operator_state_container" { type = string }
variable "ci_state_group" { type = string }
variable "ci_state_account" { type = string }

variable "enable_nonproduction_grants" {
  type     = bool
  default  = false
  nullable = false
  validation {
    condition     = !var.enable_nonproduction_grants || var.approved_subject == local.subject
    error_message = "Explicit approval of this exact immutable subject is required."
  }
}
variable "main_client_id" {
  type = string
  validation {
    condition = (
      alltrue([for id in local.github_ids : can(regex("^[1-9][0-9]{0,19}$", id))]) &&
      (local.main || !local.no_release) &&
      length(distinct(concat([var.main_client_id], local.identities))) == length(local.identities) + 1 &&
      alltrue([for id in concat([var.main_client_id], local.identities) : can(regex(local.uuid, id)) && id != "00000000-0000-0000-0000-000000000000"])
    )
    error_message = "Supply numeric immutable IDs and distinct lowercase UUIDs. A release requires a separate app and principal."
  }
}
variable "test_group" {
  type = string
  validation {
    condition = (
      local.valid_accounts && local.valid_containers &&
      alltrue([for group in concat([var.test_group], local.groups) : can(regex("^[-a-zA-Z0-9_().]{1,90}$", group)) && !endswith(group, ".")]) &&
      alltrue([for group in local.groups : lower(group) != lower(var.test_group)]) &&
      lower(var.attestation_group) != lower(var.ci_state_group) &&
      var.attestation_account != var.ci_state_account &&
      var.attestation_container != var.operator_state_container
    )
    error_message = "Use an isolated test group and operator-owned storage outside CI. Separate attestations from private state."
  }
}
variable "approved_subject" {
  type    = string
  default = null
}
