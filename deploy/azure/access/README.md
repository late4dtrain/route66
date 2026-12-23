# Provisioning access for live tests

## Inputs and state

Manage the [Entra federation](../federation.md) and Azure role assignments directly. Use separate service principals for protected main and the release environment. Verify the exact immutable subject before granting access. An administrator grants [conditioned state access](../state-access.md) separately. No administrator Terraform backend is needed.

## Inspect and enable the baseline

Use Azure IAM on the dedicated disposable workload group only. Verify the principal object ID against Entra. Use a custom role with that group as its only assignable scope and assignment scope. Use these Actions and DataActions with no other grants, including inherited access. Blob delegation is for temporary ACI input and results. The shared backend must be outside this group.

```json
{
  "Actions": [
    "Microsoft.Resources/subscriptions/resourceGroups/read",
    "Microsoft.Resources/subscriptions/resourceGroups/resources/read",
    "Microsoft.Authorization/roleDefinitions/read",
    "Microsoft.Authorization/roleAssignments/read",
    "Microsoft.ServiceBus/namespaces/read",
    "Microsoft.ServiceBus/namespaces/write",
    "Microsoft.ServiceBus/namespaces/delete",
    "Microsoft.Storage/storageAccounts/read",
    "Microsoft.Storage/storageAccounts/write",
    "Microsoft.Storage/storageAccounts/delete",
    "Microsoft.ContainerInstance/containerGroups/read",
    "Microsoft.ContainerInstance/containerGroups/write",
    "Microsoft.ContainerInstance/containerGroups/delete",
    "Microsoft.Storage/storageAccounts/blobServices/generateUserDelegationKey/action",
    "Microsoft.Storage/storageAccounts/blobServices/containers/read",
    "Microsoft.Storage/storageAccounts/blobServices/containers/write"
  ],
  "DataActions": [
    "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
    "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write",
    "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/delete"
  ],
  "NotActions": [],
  "NotDataActions": []
}
```

Review the [test identities](../bootstrap/README.md), confirm state isolation and complete the [trial](../terraform/README.md#first-authorised-trial) before enabling releases. CI cannot create roles or identities.

## Revocation

Disable admissions, preserve main recovery and reconcile state with the actual workload inventory. After verified cleanup, remove the exact trust and assignments, check inherited access and allow issued credentials to expire. Verify revocation before retiring unused role definitions. Preserve shared state.
