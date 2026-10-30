terraform {
  required_version = ">= 1.9.0"

  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "~> 5.10"
    }

    random = {
      source  = "hashicorp/random"
      version = "~> 3.9"
    }
  }
}

provider "azurerm" {
  # azurerm 5 registers no resource providers by default; these are the ones this configuration uses.
  resource_providers_to_register = ["Microsoft.ServiceBus", "Microsoft.Storage"]

  features {
    resource_group {
      # The resource group only exists for one test run, so whatever the tests leave in it goes with it.
      prevent_deletion_if_contains_resources = false
    }

    storage {
      # Only the storage account itself is managed here, so Terraform never needs the account's data plane.
      data_plane_available = false
    }
  }
}
