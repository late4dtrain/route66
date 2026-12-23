# Provisioning app federation

Use one dedicated single-tenant application for approved manual infrastructure and integration jobs on `main` and scheduled recovery. Use a separate application for release tags. PRs and ordinary pushes to `main` need no Azure access. The [application helper](../../build/entra_federation.py) prepares a review file or makes read-only checks. It cannot create an app, change trust or grant access. A trust lets every token-enabled job matching its subject seek an Entra token, so review all code and write paths on that ref. Do not activate while those paths are unprotected.

| Approved ref | Allowed use |
|---|---|
| `refs/heads/main` | Reviewed manual trials, infrastructure operations and recovery. Manual integration never publishes packages. |
| `refs/tags/v1.0.0-pre.1` (example) | One prerelease with its own live tests, verified cleanup and approval for publication. |
| `refs/tags/v1.0.0` (example) | One stable release with a separate approval and fresh live tests and cleanup, even when the commit is identical. |

Approve a single exact tag at a time. Finish recovery and revoke the prior tag's access before preparing the next trust. Protect tag creation, prevent moves and deletion, and verify the exact main merge commit and [passing checks](terraform/README.md#pr-execution-and-the-merge-check) before creating a release tag. A tag can trigger a paid deployment and publish to NuGet.

## Prepare the exact trust offline

1. Work outside Actions on a trusted checkout. Keep operator files outside the repository in a private directory. Use the same reviewed [access inputs](access/README.md) for this procedure and the access root. Set `PRIVATE` to that directory's absolute path. Keep `enable_nonproduction_grants` off.
2. For the CI app `route66-github-azure-ci`, select `refs/heads/main`. For `route66-github-azure-release`, use one approved full tag ref such as `refs/tags/v1.0.0-pre.1`. Set both release identifiers in addition to the main pair. Use the **application client ID** and the **enterprise application object ID** for each pair. Keep the proof app separate.
3. Generate the [Azure CLI credential file](https://learn.microsoft.com/en-us/cli/azure/ad/app/federated-credential#az-ad-app-federated-credential-create). The output must be new. The helper does not contact GitHub or Azure in this mode.

```sh
python3 -B build/entra_federation.py prepare "$PRIVATE/access.tfvars.json" \
  --output "$PRIVATE/federation.json"
```

Review the issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange` and [immutable GitHub subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims). Compare both numeric IDs with the repository and the [main preflight](../../.github/workflows/azure-preflight.yml). The preflight proves only the main ref. Compare the proposed release subject with the separately approved full tag ref and verify the actual claims during the authorised release. A synthetic payload alone cannot establish the actual subject. Do not create a tag to test sign-in. Never add a wildcard, pull request, development branch or name-only trust.

## Choose the audit for the current identity

Use an independent operator authenticated to the intended subscription and tenant in Azure CLI and to GitHub.com in GitHub CLI. Run [readiness checks](readiness.md). Both the offline inputs and the public repository metadata must match the [pinned owner and repository IDs](../../build/azure_scope.py). All modes verify the single-tenant application and enterprise application, reject alternate credentials, redirects, API permission requests, [transitive memberships](https://learn.microsoft.com/en-us/graph/api/serviceprincipal-list-transitivememberof), app role assignments and delegated grants, and inspect federation. The helper never changes settings or prints the private response bodies.

| Mode | Expected federation | Visible Azure role assignments |
|---|---|---|
| `audit-empty` | No credential. Use only before adding a new trust or after complete revocation. | Must be empty |
| `audit-before-grants` | Exactly the approved credential. Use before granting the first role, including backend access. | Must be empty |
| `audit-trust` | Exactly the approved credential. Use to recheck federation once access is in place. | Not queried. Review grants separately. |

**Existing main trust.** If the CI registration already has `route66-main` and no grants, run the following check. Skip credential creation. If the check fails, investigate with the owner before proceeding. Never add another credential or remove existing access to make the audit pass.

```sh
python3 -B build/entra_federation.py audit-before-grants "$PRIVATE/access.tfvars.json"
```

The two pre-grant checks use the service principal object ID and an [explicit subscription with child and inherited assignments](https://learn.microsoft.com/en-us/azure/role-based-access-control/role-assignments-list-cli). They reject unexpected results and failed reads. An empty list covers only what this operator can see. Review management groups, other subscriptions, directory roles, privileged eligibility, ownership, delegated access and service-specific permissions separately. Record any gaps and resolve them before enabling access. A successful sign-in does not establish the scope of resource permissions.

## New credential only

When creating a trust for the first time, start with an app that has no federated credentials or grants.

```sh
python3 -B build/entra_federation.py audit-empty "$PRIVATE/access.tfvars.json"
```

Only after the empty audit passes and a reviewer confirms the exact subject, identity and safeguards, the administrator can use **Certificates & secrets → Federated credentials → Add credential → Other issuer** and copy the fields from the private JSON. Alternatively the administrator can use the following command with the **application registration object ID** independently checked against the client ID. The application object differs from the enterprise application object. Use one method only.

```sh
az ad app federated-credential create --id "$APPLICATION_OBJECT_ID" \
  --parameters "$PRIVATE/federation.json" --output none
```

Allow propagation, then check the new trust and absence of visible role assignments.

```sh
python3 -B build/entra_federation.py audit-before-grants "$PRIVATE/access.tfvars.json"
```

Require one exact credential with the approved name, issuer, subject and audience. Review [provisioning access](access/README.md) and [state access](state-access.md) separately. Test subject restrictions, allowed scope, denied neighbouring scope, revocation and cancellation during the approved manual trial before enabling releases.

## Revoke

Stop new deployments. Preserve recovery access until [cleanup](terraform/README.md#migration-and-interrupted-runs) is complete. Check the original registration, exact credential name and subject against the approved file. Have the operator remove only that credential and its explicitly reviewed role assignments. Check for surviving access and allow issued tokens to expire. Repeat the empty audit before approving a new release ref. Never delete the shared state, pre-created groups or proof app as part of this procedure.
