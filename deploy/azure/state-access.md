# Review access to the shared state container

**Leave live access disabled.** This is an offline preparation step for the [CI backend](terraform/README.md). It grants nothing. Keep the existing private state container, its coordinates and all review files outside the repository. [Direct IAM](bootstrap/README.md) needs no administrator state. No new group, account or container is required. A test identity, PR checkout or test runner must never receive backend access.

| Prefix inside the existing container | Access and retained records |
|---|---|
| `route66/<lowercase-subscription-id>/` | Main and release provisioning principals. Each deployment has its own state key, active and completed [records](terraform/README.md#state-and-prerequisites) and identity reuse guards under `records/guards/`. Both principals must see the same history so main can recover releases. |
| `route66-admin/<lowercase-subscription-id>/` | Reserved denial boundary for legacy state and synthetic tests. Do not create administrator state for direct IAM. |

These paths are independent because the CI condition includes the slash after `route66`. Private container visibility alone cannot protect either prefix against a broader grant. Protect versions and retain the guard history. Exclude both prefixes from automatic expiration. Missing history or ambiguous ownership blocks activation and requires reconciliation.

## Generate a private review

1. From an independently reviewed checkout on an operator workstation, verify the Azure public cloud tenant, subscription, existing resource group, account and container against the owner's records. Verify the standard Blob endpoint, private container, flat namespace, access controls and retention. Reserve both exact prefixes above exclusively for this repository. Reject any overlapping use. Verify that owners and other writers cannot substitute state or grant themselves access through unrelated automation.
2. Identify the **service principal object ID** of the trusted main provisioning app in that tenant. Use a separate review for an explicitly approved release principal. Exclude the proof app, application client IDs, user identities and all managed test identities. Verify that each proposed principal already has controlled sign-in paths and no access to adjacent state through other roles, group membership, inheritance, shared keys, SAS or delegated permissions. Azure [evaluates other grants independently](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac-security).
3. Create a private local directory outside any checkout. Restrict it to the operator with mode `0700` on POSIX or a verified private ACL on Windows. Write `backend.json` there using exactly five string fields. Substitute the verified values privately.

```json
{
  "subscription_id": "<lowercase subscription UUID>",
  "principal_id": "<lowercase provisioning service principal object UUID>",
  "resource_group": "<existing state resource group>",
  "storage_account": "<existing state account>",
  "container": "<existing private state container>"
}
```

With `PRIVATE` set to the directory's absolute path, run from the repository root in a POSIX shell.

```bash
python3 -B .github/scripts/state_access.py --prepare-review \
  --input "$PRIVATE/backend.json" --output "$PRIVATE/state-review.json"
```

The [generator](../../.github/scripts/state_access.py) makes no Azure calls, reads no credentials and refuses an existing destination. It produces one private review file with the ARM resource ID and request body for a [custom role definition](https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles#rest-api) and a [conditional assignment](https://learn.microsoft.com/en-us/rest/api/authorization/role-assignments/create?view=rest-authorization-2022-04-01). Verify the tenant, principal, permissions and endpoints independently. Review the complete pair together. Never submit an incomplete or unconditioned assignment.

## Review before any grant

- Check the role's single `assignableScopes` value and the assignment's parent against the exact existing container ID ending in `/blobServices/default/containers/<container>`. [Resource-specific assignable scopes](https://learn.microsoft.com/en-us/azure/role-based-access-control/role-definitions#assignablescopes) limit reuse. Use one definition for this container. Verify deterministic IDs are unused or already match exactly. Never overwrite a conflicting role or assignment.
- The only data actions are `blobs/read` and `blobs/write`. The latter allows [creating or replacing a blob](https://learn.microsoft.com/en-us/rest/api/storageservices/put-blob#permissions), [updating metadata](https://learn.microsoft.com/en-us/rest/api/storageservices/set-blob-metadata#permissions) and [lease operations](https://learn.microsoft.com/en-us/rest/api/storageservices/lease-blob#permissions), including breaking leases. Restrict the trusted code accordingly. No control-plane actions, delete, key lookup, user delegation, wildcard permissions or separate workspace administration are included.
- Inspect the assignment's exact principal, role ID and version `2.0` condition. Require the named container and a flat namespace. [Blob path](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac-attributes#blob-path) constrains ordinary reads and all writes. [List Blobs](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac-examples) shares the read action and needs its own request-prefix guard. Require case-sensitive `StringStartsWith` on all three, the lowercase UUID and trailing slash, with no leading slash or container component. A principal with this assignment can read and change **all** Route66 state and records in this prefix.
- The [AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm) uses Entra Blob data-plane authentication, OIDC, a standard endpoint and the default workspace. Keep endpoint lookup off. [Upstream workspace discovery](https://github.com/hashicorp/terraform/blob/main/internal/backend/remote-state/azure/backend_state.go) requests a prefix derived from the state key. Verify the actual pinned binary in the trial. Keep old state, active records and completed records under owner-controlled retention.
- Obtain explicit permission for the grant, network and trial costs. Only the independent administrator may then create or verify the reviewed definition and create the conditioned assignment, with the condition present **at creation**. Read back both objects and compare the scope, principal, actions, condition and version before testing. Record the owner, expiry, assignment ID and revocation plan privately.

## Small hosted check before activation

After separate approval of the conditional grant, storage requests and retained fixture, run [Azure state permission check](../../.github/workflows/azure-state-check.yml) once on the current protected main. Leave `ROUTE66_AZURE_ENABLED` unset or `false`. Set the main client, tenant, subscription and three state backend secrets in the [setup guide](terraform/README.md#github-actions-setup). Verify the client maps to the approved enterprise application.

Run `sha256sum "$PRIVATE/state-review.json"` on the independently reviewed, unmodified file generated above. Enter only its 64 lowercase hex digits in `review_sha256`, leave `drill_sha256` empty for the small test, select the confirmation box and start a fresh run. Never paste the file contents or its path into GitHub. Before contacting Blob Storage, the job reconstructs the proposed grant from the token's service principal and configured backend and compares the digest. This catches the wrong principal or target. Verify the assigned role and condition in Azure separately.

The [probe](../../.github/scripts/state_probe.py) creates one small marker under `route66/<subscription-id>/probes/ci-<run-id>-1.txt` only if absent, reads it back and checks the exact listing. It requests at most one result per negative list. Broader lists and deletion of that exact marker must return a Blob permission denial. An unexpected success, network error or ambiguous response fails the check. Treat any unexpected access as a reason to stop and withdraw the trial grant.

The marker normally remains because CI must lack delete permission. The administrator should verify its path and contents and clean it up under the approved retention policy, including after interrupted runs. The check does not provision services or exercise Terraform locking, expiry or other-container writes. Complete the remaining checks below before activation.

## Prove the boundary before activation

Run the drill separately for each approved principal using trusted code on the approved network with fresh OIDC credentials. If a principal has no independently authorized non-publishing test path, leave its grant disabled. Never create a release tag for a trial. The operator prepares uniquely named disposable fixtures under the approved CI prefix, under the administrator prefix, under a sibling prefix and in a neighbouring container where one already exists. Use synthetic contents and capture baseline ETags, metadata and lease status. Never target real neighbouring state.

### Run the extended check on main

Use the same **Azure state permission check** workflow with the live switch off. It shares the live workflow's concurrency group. Drain any existing deployments first.

Dispatch on protected `main` for the CI identity. For the release identity, a repository administrator must dispatch on a protected `v-oidc-proof-<positive integer>` tag pointing at the current main commit. Verify the `azure-release` environment subject first. This path uses `AZURE_RELEASE_CLIENT_ID`, requires the full drill digest and excludes version tags. The release workflow ignores proof tags. Use new fixtures and the matching role review for each principal.

1. As the administrator, generate a fresh 16-byte random nonce encoded as lowercase hex. Use [fixtures](../../.github/scripts/state_drill.py) to derive the exact synthetic paths for this subscription, nonce and optional neighbouring container. Use `null` only if no other suitable container exists. Create each fixture only if absent. Confirm each corresponding `.new` sibling is absent. Save the quoted ETags in the returned order. Record the metadata and lease state privately.
2. Independently enumerate the CI guard prefix. Hash the UTF-8 bytes of the full blob names sorted and joined by LF without a trailing newline. Use the SHA-256 of empty bytes for an empty list. Do not create fake guards.
3. Prepare a small UTF-8 JSON object containing only `nonce`, `other` (the container name or null), `guards` (the lowercase SHA-256 above) and `etags` (the ordered array). Hash the exact file bytes with SHA-256. Upload it as `probes/<digest>.json` under the approved CI prefix using create-only conditions. Enter only this digest in `drill_sha256` alongside the role digest. Use a fresh dispatch and never retry a used run ID.
4. The [extended check](../../.github/scripts/state_drill.py) repeats the small test, verifies the inventory digest, exercises a finite lease, checks denials and lists the unused state key before running the [provider-free Terraform test](../../.github/scripts/state_backend.py). The latter deliberately declines a pending output change after confirming another process cannot lock the same key. It removes the synthetic output through an inspected plan. No provider resources are in the configuration.
5. Independently verify the original neighbouring fixtures and their metadata and ETags are unchanged, leases are available, and no `.new` paths exist. Confirm that only the expected test markers, proof, create-only `probes/<digest>.used` claim and empty Terraform state remain. Keep the claim and empty state for reconciliation. Remove disposable files only with separately approved, narrowly scoped access and exact conditions. A successful workflow alone cannot verify the operator's checks or release identity.

After interruption inspect the exact drill key for a remaining lease. Stop if the lock owner or state is uncertain. Never force-unlock, overwrite a key or reuse the same inventory after failure.

| Test | Required observation |
|---|---|
| Authentication and allowed path | Confirm the tenant and object ID. Create a fresh block blob with `If-None-Match: *`, read it, update with the correct ETag and verify a stale ETag fails. List with the exact approved prefix, a state-key prefix and `route66/<lowercase-subscription-id>/records/guards/`. Check pagination and compare the guard listing against an independent inventory. Require only matching names. Never seed fake guard files into the live history. |
| Locking | Acquire a short finite lease on the allowed fixture, update metadata and content with the lease ID, verify a competing writer fails, release and verify the lease has expired or cleared. Never force-unlock. |
| Neighbour access | Require a storage authorization denial for reading, inspecting, creating, overwriting, updating metadata and acquiring a lease on disposable administrator, sibling and available other-container fixtures. Include case changes and a sibling with extra characters immediately after the UUID. Attempt deletion only on a disposable allowed fixture and require denial. |
| Listing | Require authorization denial with absent or empty prefix, `route66/`, the approved UUID missing its trailing slash, a different UUID, a case change, `route66-admin/`, the exact administrator prefix, its individual key prefixes and an unrelated prefix. Check each through the Blob API, without client-side filtering. |
| Pinned backend | With an unused approved drill ID and an isolated provider-free configuration using [backend.tf](terraform/backend.tf) and [init-ci.sh](terraform/init-ci.sh), run initialization, default workspace discovery, a locked plan and an output-only state write. Reopen the same key, verify lock contention and release, then remove the synthetic output through Terraform. Verify the empty state and any drill records remain recoverable. |

A denial requires an authenticated, service-side permission failure such as HTTP 403 with `AuthorizationPermissionMismatch` and a working positive control. Missing resources, network blocks, invalid tokens, lease conflicts and empty list responses prove nothing. Verify administrator and neighbouring fixtures are unchanged independently. Verify separately that the administrator can initialise each of the three administrator keys and perform the necessary list, read, write and lease operations on disposable administrator fixtures. Record only sanitized outcomes and request IDs privately. The owner handles fixture cleanup and retention.

**Stop on any unexpected result.** Keep new admissions disabled, preserve recovery for existing deployments and have the independent administrator withdraw failed trial assignments. If this backend needs broader listing, account access, an unsupported condition or unconditioned data roles, leave live testing off. Review the isolation design with the owner and repeat the drill before changing CI. Never widen permissions on shared storage, bypass locking, use keys or silently change the backend.
