locals {
  uuid         = "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$"
  groups       = [var.identity_group, var.ci_state_group]
  required_ids = [var.tenant_id, var.subscription_id, var.main_principal_id]
  release_ids  = [var.release_client_id, var.release_principal_id]
  no_release   = var.release_client_id == null && var.release_principal_id == null
  identities   = local.no_release ? local.required_ids : concat(local.required_ids, local.release_ids)
}

variable "tenant_id" { type = string }
variable "subscription_id" { type = string }
variable "owner_id" { type = string }
variable "repository_id" { type = string }
variable "trusted_ref" {
  type = string
  validation {
    condition     = contains(["refs/heads/main", "environment:azure-release"], var.trusted_ref)
    error_message = "Use only the exact main ref or the protected azure-release environment."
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
variable "ci_state_group" { type = string }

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
      var.owner_id == "52351969" && var.repository_id == "889549186" &&
      (local.main || !local.no_release) &&
      length(distinct(concat([var.main_client_id], local.identities))) == length(local.identities) + 1 &&
      alltrue([for id in concat([var.main_client_id], local.identities) : can(regex(local.uuid, id)) && id != "00000000-0000-0000-0000-000000000000"])
    )
    error_message = "Supply the verified Route66 owner and repository IDs and distinct lowercase UUIDs. A release requires a separate app and principal."
  }
}
variable "test_group" {
  type = string
  validation {
    condition = (
      alltrue([for group in concat([var.test_group], local.groups) : can(regex("^[-a-zA-Z0-9_().]{1,90}$", group)) && !endswith(group, ".")]) &&
      alltrue([for group in local.groups : lower(group) != lower(var.test_group)]) &&
      lower(var.identity_group) != lower(var.ci_state_group)
    )
    error_message = "Keep workload and identity groups separate from each other and the CI state group."
  }
}
variable "approved_subject" {
  type    = string
  default = null
}
