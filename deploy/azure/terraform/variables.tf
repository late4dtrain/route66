variable "subscription_id" {
  description = "Approved test subscription, in lowercase."
  type        = string

  validation {
    condition     = can(regex("^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$", var.subscription_id))
    error_message = "Use a lowercase subscription GUID."
  }
}

variable "resource_group" {
  description = "Existing test-only resource group."
  type        = string

  validation {
    condition     = can(regex("^[A-Za-z0-9_.()-]{1,90}$", var.resource_group)) && !endswith(var.resource_group, ".")
    error_message = "Use the name of the approved test group."
  }
}

variable "location" {
  description = "Recorded region for temporary services. Resource group metadata may be stored elsewhere."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,30}$", var.location))
    error_message = "Use the lowercase Azure region code."
  }
}

variable "deployment_id" {
  description = "Unique deployment ID used in the state key and run record."
  type        = string

  validation {
    condition     = can(regex("^ci-[1-9][0-9]{0,19}-[1-9][0-9]{0,19}$", var.deployment_id))
    error_message = "Use the original CI run ID and attempt."
  }
}

locals {
  # Mirror .github/scripts/release.py. Only the three assembly components have a numeric upper bound.
  number     = "(0|[1-9][0-9]*)"
  identifier = "(${local.number}|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)"
  tag        = "^v${local.number}[.]${local.number}[.]${local.number}(-${local.identifier}([.]${local.identifier})*)?$"
}

variable "release" {
  description = "Exact verified version tag or manual rehearsal marker in the original run record."
  type        = string
  nullable    = false

  validation {
    condition = var.release == "manual" || (
      length(var.release) <= 256 && can(regex(local.tag, var.release)) &&
      try(alltrue([for part in split(".", split("-", trimprefix(var.release, "v"))[0]) : tonumber(part) <= 65534]), false)
    )
    error_message = "Use manual or a release tag of at most 256 characters with assembly version components from 0 to 65534."
  }
}

variable "revision" {
  description = "Exact source commit under test."
  type        = string

  validation {
    condition     = can(regex("^[a-f0-9]{40}$", var.revision))
    error_message = "Use a full lowercase Git commit SHA."
  }
}

variable "created_at" {
  description = "Original UTC creation timestamp from the run record."
  type        = string

  validation {
    condition     = can(regex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", var.created_at)) && can(timecmp(var.created_at, var.created_at))
    error_message = "Use a UTC timestamp in YYYY-MM-DDThh:mm:ssZ format."
  }
}

variable "expires_at" {
  description = "UTC deadline for orphan recovery."
  type        = string

  validation {
    condition = can(regex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", var.expires_at)) && try(
      timecmp(var.expires_at, var.created_at) > 0 && timecmp(var.expires_at, timeadd(var.created_at, "2h")) <= 0, false
    )
    error_message = "Set expiry in UTC after creation and within two hours."
  }
}

variable "tenant_id" {
  description = "Approved Entra tenant."
  type        = string
  validation {
    condition     = can(regex("^[a-f0-9]{8}-([a-f0-9]{4}-){3}[a-f0-9]{12}$", var.tenant_id)) && var.tenant_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Use a non-zero lowercase GUID."
  }
}
