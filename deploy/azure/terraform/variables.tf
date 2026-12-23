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
  # Mirror build/release.py. Only the three assembly components have a numeric upper bound.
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

locals {
  reserved_ipv4 = "^(0|10|127|169[.]254|172[.](1[6-9]|2[0-9]|3[01])|192[.]168|192[.]0[.](0|2)|192[.]88[.]99|198[.](18|19|51[.]100)|203[.]0[.]113|100[.](6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])|22[4-9]|2[34][0-9]|25[0-5])[.]"
}

variable "tenant_id" {
  description = "Approved Entra tenant."
  type        = string
  validation {
    condition     = can(regex("^[a-f0-9]{8}-([a-f0-9]{4}-){3}[a-f0-9]{12}$", var.tenant_id)) && var.tenant_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Use a non-zero lowercase GUID."
  }
}

variable "sql_admin_id" {
  description = "Independently controlled SQL administrator object ID."
  type        = string
  validation {
    condition     = can(regex("^[a-f0-9]{8}-([a-f0-9]{4}-){3}[a-f0-9]{12}$", var.sql_admin_id)) && var.sql_admin_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Use a non-zero lowercase GUID."
  }
}

variable "sql_admin_login" {
  description = "Expected Entra administrator login from the trusted identity inventory."
  type        = string
  validation {
    condition     = can(regex("^[a-zA-Z0-9][a-zA-Z0-9_.@-]{0,127}$", var.sql_admin_login))
    error_message = "Invalid Entra administrator login."
  }
}

variable "sql_setup_ipv4" {
  description = "Verified setup runner egress IP."
  type        = string
  validation {
    condition     = try(cidrhost("${var.sql_setup_ipv4}/32", 0) == var.sql_setup_ipv4 && !strcontains(var.sql_setup_ipv4, ":") && !can(regex(local.reserved_ipv4, var.sql_setup_ipv4)), false)
    error_message = "Specify a single public IPv4 address observed on the setup runner."
  }
}

variable "sql_test_ipv4" {
  description = "Verified test runner egress IP."
  type        = string
  validation {
    condition     = try(cidrhost("${var.sql_test_ipv4}/32", 0) == var.sql_test_ipv4 && !strcontains(var.sql_test_ipv4, ":") && !can(regex(local.reserved_ipv4, var.sql_test_ipv4)), false)
    error_message = "Specify a single public IPv4 address observed on the test runner."
  }

  validation {
    condition     = var.sql_test_ipv4 != var.sql_setup_ipv4
    error_message = "Setup and test runners require distinct addresses."
  }
}
