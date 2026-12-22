provider "azurerm" {
  subscription_id                 = var.subscription_id
  resource_provider_registrations = "none"

  tenant_id = var.tenant_id
  use_oidc  = true
  use_cli   = false
  features {}
}

provider "azapi" {
  subscription_id            = var.subscription_id
  tenant_id                  = var.tenant_id
  use_oidc                   = true
  use_cli                    = false
  skip_provider_registration = true
}
