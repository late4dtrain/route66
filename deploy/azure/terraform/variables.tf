variable "location" {
  description = "Azure region for the resources."
  type        = string
  default     = "westeurope"
}

variable "name_prefix" {
  description = "Start of every resource name; a random suffix keeps the names unique."
  type        = string
  default     = "route66-tests"

  validation {
    # The storage account name is the prefix without hyphens plus six characters, and can be at most 24 long.
    condition     = can(regex("^[a-z][a-z0-9-]*[a-z0-9]$", var.name_prefix)) && length(replace(var.name_prefix, "-", "")) <= 18
    error_message = "Use lowercase letters, digits and hyphens, starting with a letter, with at most 18 letters and digits."
  }
}

variable "run_id" {
  description = "Who created the resources, such as a GitHub Actions run; kept in the run tag to find anything left behind."
  type        = string
  default     = "local"
}

variable "tags" {
  description = "Extra tags for every resource."
  type        = map(string)
  default     = {}
}
