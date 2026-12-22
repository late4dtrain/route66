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
  description = "Approved region shared by the test group and its temporary resources."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,49}$", var.location))
    error_message = "Use the lowercase Azure region code."
  }
}

variable "deployment_id" {
  description = "Unique deployment ID used in the state key and run record."
  type        = string

  validation {
    condition     = can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", var.deployment_id))
    error_message = "Use 1-63 lowercase letters, digits or interior hyphens."
  }
}

variable "pr_number" {
  description = "Pull request number, or 0 for non-PR runs."
  type        = string

  validation {
    condition     = can(regex("^(0|[1-9][0-9]{0,19})$", var.pr_number))
    error_message = "Use a decimal PR number or 0."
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
