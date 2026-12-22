provider "azurerm" {
  subscription_id                 = var.subscription_id
  resource_provider_registrations = "none"

  features {
    storage {
      data_plane_available = false
    }
  }
}
