terraform {
  required_version = ">= 1.9.0"

  # Independent administrator state only. Never load CI backend settings here.
  backend "azurerm" {
    use_azuread_auth = true
    use_cli          = true
    use_oidc         = false
    use_msi          = false
  }

  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "= 5.10.0"
    }
  }
}

provider "azurerm" {
  subscription_id                 = var.subscription_id
  tenant_id                       = var.tenant_id
  resource_provider_registrations = "none"
  use_cli                         = true
  use_oidc                        = false
  use_msi                         = false
  features {}
}
