provider "azurerm" {
  resource_providers_to_register = ["Microsoft.ServiceBus", "Microsoft.Storage"]

  features {
    resource_group {
      # Test resources may create entities that are not managed individually by Terraform.
      prevent_deletion_if_contains_resources = false
    }

    storage {
      data_plane_available = false
    }
  }
}
