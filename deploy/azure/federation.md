# Provisioning app federation

Use one dedicated single-tenant application for approved manual infrastructure and integration jobs on `main` and scheduled recovery. Use a separate application for release tags. PRs and ordinary pushes to `main` need no Azure access. The [application helper](../../.github/scripts/entra_federation.py) prepares a review file or makes read-only checks. It cannot create an app, change trust or grant access. A trust lets every token-enabled job matching its subject seek an Entra token, so review all code and write paths on that ref. Do not activate while those paths are unprotected.

| Application | `trusted_ref` input | Exact subject |
|---|---|---|
| `route66-github-azure-ci` | `refs/heads/main` | `repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main` |
| `route66-github-azure-release` | `environment:azure-release` | `repo:late4dtrain@52351969/route66@889549186:environment:azure-release` |

## Protect the environment before federation

Use separate [GitHub environments](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments) named `azure-release` and `nuget`. For each select only one **tag** rule `v*`, no branches, no administrators bypassing protection, no required reviewers, no wait timers or other approval rules. Keep Azure infrastructure secrets at the repository level. Leave the Azure environment free of overrides and keep only `NUGET_USER` in the publishing environment. Restrict who can create release tags and prohibit moving or deleting them. Run [readiness](readiness.md) and check actual rules and bypass lists.

The [environment subject](https://docs.github.com/en/actions/reference/security/oidc#filtering-for-a-specific-environment) replaces the ref in the subject. Any eligible workflow requesting an ID token under that environment could authenticate. Restrict workflow writers, verify the creation event, immutable repository IDs, exact tag version, SHA, attempt and [passing checks](terraform/README.md#pr-execution-and-the-merge-check) independently. Attach the environment to privileged tag jobs including cleanup. Keep the candidate test VM free of Azure OIDC authority. Scheduled recovery uses main.

Before adding trust, run the manual [Azure CI preflight](../../.github/workflows/azure-preflight.yml) with `release_subject` on an independently authorised protected diagnostic tag such as `v-oidc-proof-1` pointing to current main. The tag must already include this workflow and the release trigger exclusion for `v-oidc-proof-*`. This reserved prefix is outside the version syntax. The diagnostic compares GitHub claims without signing in to Azure. Protect the tag and the environment before use. Do not add any Azure grants for this check. Keep tag restrictions in place. Do not create a normal release tag as a probe. A protected version tag can trigger paid Azure work and publication. After activation the pipeline requires fresh tests, teardown and purge for each release or prerelease. It never asks an operator to create credentials for individual tags.

## Prepare the exact trust offline

1. Work outside Actions on a trusted checkout. Keep operator files outside the repository in a private directory. Prepare a private `access.json` with string fields `owner_id`, `repository_id`, `tenant_id`, `subscription_id`, `main_client_id`, `main_principal_id` and `trusted_ref` (`refs/heads/main` or `environment:azure-release`). For release also include `release_client_id` and `release_principal_id`. Use principal object IDs from Enterprise applications. Set `PRIVATE` to that directory's absolute path. Defer [role grants](access/README.md) until verification.
2. For the CI app `route66-github-azure-ci`, select `refs/heads/main`. For `route66-github-azure-release`, use `environment:azure-release`. Set both release identifiers in addition to the main pair. Use the **application client ID** and the **enterprise application object ID** for each pair. Keep the proof app separate.
3. Generate the [Azure CLI credential file](https://learn.microsoft.com/en-us/cli/azure/ad/app/federated-credential#az-ad-app-federated-credential-create). The output must be new. The helper does not contact GitHub or Azure in this mode.

```sh
python3 -B .github/scripts/entra_federation.py prepare "$PRIVATE/access.json" \
  --output "$PRIVATE/federation.json"
```

Review the issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange` and [immutable GitHub subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims). Compare both numeric IDs with the repository and the [main preflight](../../.github/workflows/azure-preflight.yml). A successful main preflight alone proves nothing about release trust. Compare the observed immutable environment subject with the exact release entry above. A synthetic payload alone cannot establish the actual subject. Do not create a tag to test sign-in. Never add a wildcard, pull request, development branch or name-only trust.

## Choose the audit for the current identity

Use an independent operator authenticated to the intended subscription and tenant in Azure CLI and to GitHub.com in GitHub CLI. Run [readiness checks](readiness.md). Both the offline inputs and the public repository metadata must match the [pinned owner and repository IDs](../../.github/scripts/azure_scope.py). All modes verify the single-tenant application and enterprise application, reject alternate credentials, redirects, API permission requests, [transitive memberships](https://learn.microsoft.com/en-us/graph/api/serviceprincipal-list-transitivememberof), app role assignments and delegated grants, and inspect federation. The helper never changes settings or prints the private response bodies.

| Mode | Expected federation | Visible Azure role assignments |
|---|---|---|
| `audit-empty` | No credential. Use only before adding a new trust or after complete revocation. | Must be empty |
| `audit-before-grants` | Exactly the approved credential. Use before granting the first role, including backend access. | Must be empty |
| `audit-trust` | Exactly the approved credential. Use to recheck federation once access is in place. | Not queried. Review grants separately. |

**Existing main trust.** If the CI registration already has `route66-main` and no grants, run the following check. Skip credential creation. If the check fails, investigate with the owner before proceeding. Never add another credential or remove existing access to make the audit pass.

```sh
python3 -B .github/scripts/entra_federation.py audit-before-grants "$PRIVATE/access.json"
```

The two pre-grant checks use the service principal object ID and an [explicit subscription with child and inherited assignments](https://learn.microsoft.com/en-us/azure/role-based-access-control/role-assignments-list-cli). They reject unexpected results and failed reads. An empty list covers only what this operator can see. Review management groups, other subscriptions, directory roles, privileged eligibility, ownership, delegated access and service-specific permissions separately. Record any gaps and resolve them before enabling access. A successful sign-in does not establish the scope of resource permissions.

## New credential only

When creating a trust for the first time, start with an app that has no federated credentials or grants.

```sh
python3 -B .github/scripts/entra_federation.py audit-empty "$PRIVATE/access.json"
```

Only after the empty audit passes and a reviewer confirms the exact subject, identity and safeguards, the administrator can use **Certificates & secrets → Federated credentials → Add credential → Other issuer** and copy the fields from the private JSON. Alternatively the administrator can use the following command with the **application registration object ID** independently checked against the client ID. The application object differs from the enterprise application object. Use one method only.

```sh
az ad app federated-credential create --id "$APPLICATION_OBJECT_ID" \
  --parameters "$PRIVATE/federation.json" --output none
```

Allow propagation, then check the new trust and absence of visible role assignments.

```sh
python3 -B .github/scripts/entra_federation.py audit-before-grants "$PRIVATE/access.json"
```

Require one exact credential with the approved name, issuer, subject and audience. Review [provisioning access](access/README.md) and [state access](state-access.md) separately. Test subject restrictions, allowed scope, denied neighbouring scope, revocation and cancellation during the approved manual trial before enabling releases.

## Revoke

Stop new deployments. Preserve recovery access until [cleanup](terraform/README.md#migration-and-interrupted-runs) is complete. Check the original registration, exact credential name and subject against the approved file. Have the operator remove only that credential and its explicitly reviewed role assignments. Check for surviving access and allow issued tokens to expire. Repeat the empty audit before approving a replacement app. Withdraw the matching [managed identity trust](bootstrap/README.md#reuse-and-recovery) separately. Never delete the shared state, pre-created groups or proof app as part of this procedure.
