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

## Check a new provisioning identity

Use an independent operator authenticated to the intended subscription and tenant in Azure CLI and to the private repository in GitHub CLI. Run [readiness checks](readiness.md). The audit requests the repository and application metadata, enterprise application, memberships, API grants, federated credentials and visible role assignments. It prints no identifiers, tokens or private response bodies. It fails on incomplete access or unexpected results. Inspect separately any permissions outside this operator's visibility, including other subscriptions, management groups, delegated access and ownership of other applications.

```sh
python3 -B build/entra_federation.py audit-empty "$PRIVATE/access.tfvars.json"
```

A new app must have no alternate credentials, redirects, API permission requests, [transitive memberships](https://learn.microsoft.com/en-us/graph/api/serviceprincipal-list-transitivememberof), app role assignments or delegated grants. If the portal supplied a default permission or the app already has access, stop and review with its owner. The helper never removes existing settings.

## Add only after separate approval

After a reviewer confirms the exact subject, identity and safeguards, the administrator can use **Certificates & secrets → Federated credentials → Add credential → Other issuer** and copy the fields from the private JSON. Alternatively the administrator can use the following command with the **application registration object ID** independently checked against the client ID. The application object differs from the enterprise application object. Only this command changes federation.

```sh
az ad app federated-credential create --id "$APPLICATION_OBJECT_ID" \
  --parameters "$PRIVATE/federation.json" --output none
```

Allow propagation, then check the trust without changing any access.

```sh
python3 -B build/entra_federation.py audit-trust "$PRIVATE/access.tfvars.json"
```

Require one exact credential with the approved name, issuer, subject and audience. The trust audit does not certify Azure RBAC. Review [provisioning access](access/README.md) and [state access](state-access.md) separately. Test subject restrictions, allowed scope, denied neighbouring scope, revocation and cancellation during the approved manual trial before enabling releases.

## Revoke

Stop new deployments. Preserve recovery access until [cleanup](terraform/README.md#migration-and-interrupted-runs) is complete. Check the original registration, exact credential name and subject against the approved file. Have the operator remove only that credential and its explicitly reviewed role assignments. Check for surviving access and allow issued tokens to expire. Repeat the empty audit before approving a new release ref. Never delete the shared state, pre-created groups or proof app as part of this procedure.
