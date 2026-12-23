# Temporary Azure test infrastructure

Use this runbook for [temporary Azure integration tests](../../../plan/phase-9b-temporary-azure-pr-tests.md). **PRs and ordinary pushes to main do not provision Azure resources.** For this public repository, verify [runner isolation](../readiness.md#choose-a-fixed-network-path), independent review and the [required checks](#pr-execution-and-the-merge-check) before enabling live access.

| Trigger | Required checks and outcome |
|---|---|
| Pull request | Component checks, both container suites and offline Terraform validation on the proposed merge |
| Push to `main` | Component checks and both container suites on the exact pushed commit |
| Manual integration on `main` | Offline by default. Selecting Azure requires separate authorisation, the full live suite and verified teardown. Neither path publishes. |
| Prerelease or stable release tag | Verify PR and main evidence, run fresh live tests and cleanup for this exact tag, then verify packages and recheck the evidence before publication |

Keep new deployments off until the account owner approves the identities, access, network, spend and recovery procedure. All test data must be synthetic. An expiry tag records a deadline. It cannot stop charges.

## Operator setup

Run the [readiness audit](../readiness.md) to locate missing GitHub settings, branch safeguards and runner prerequisites. Prepare [exact Entra federation](../federation.md) separately for the main and release apps. Review the [provisioning access root](../access/README.md) and [shared backend conditions](../state-access.md) independently of the per-run [identity bootstrap](../bootstrap/README.md). Preparing files or passing mock tests does not create access.

Keep live permissions and spending disabled until the prerequisites are met. A disabled live environment blocks the cloud trial and both release paths. PR checks use no Azure credentials, network prerequisites or live activation settings.

## State and prerequisites

The [disposable root](main.tf) reads an existing, empty resource group. The group remains in place so its access boundary can be reused. After each attempt, verify that the group lists zero resources and that the independent operator has removed the temporary identities and grants. On each deployment it creates exactly six resources. The backend, identity group and independent administrator's stores are outside this group.

| Target | Boundary |
|---|---|
| Service Bus namespace | Standard with topics and subscriptions, TLS 1.2 and local authentication disabled |
| Storage account for Tables | StorageV2, Standard LRS, HTTPS and TLS 1.2, no anonymous blob or shared key access |
| SQL logical server | [Microsoft Entra-only authentication](https://learn.microsoft.com/en-us/azure/azure-sql/database/authentication-azure-ad-only-authentication?view=azuresql) from creation, TLS 1.2 and the independent SQL setup identity as administrator |
| SQL user database | `route66_tests`, Basic tier, 2 GB ceiling, local backup redundancy |
| Two SQL firewall rules | Exactly the approved setup and test runner IPv4 addresses, each as a single address. No subnets or all-Azure exception |

The namespace, account and server names include a deterministic suffix derived from the subscription and original deployment ID. The [plan guard](../../../build/azure_plan.py) checks the pinned providers, identities, names, scope, service settings, network rules and eight [outputs](outputs.tf). Those outputs are four resource IDs, three endpoints and a database name. The [inventory check](../../../build/azure_scope.py) also verifies the deployed settings. Service Bus and Storage use AzAPI 2.14.0 for ARM resource operations to avoid AzureRM key reads. SQL uses AzureRM 5.10.0. Prove the entire lifecycle without key access in the authorised trial.

1. Drain any previous deployments with their original checked-out configuration, lock file and backend. Never adopt unrelated or legacy state. Have the subscription administrator register `Microsoft.ServiceBus`, `Microsoft.Storage`, `Microsoft.Sql` and `Microsoft.ManagedIdentity`. Confirm region, quotas, policy and the SQL tier.
2. Agree an owner, cleanup contact, per-run and weekly limits, charge alerts and escalation route. Include runner time, network traffic and retained storage. Test notification delivery and monitor both active records independently of Actions.
3. Configure separate trusted provisioning identities for `main` and releases. Leave the proof app unchanged. Use the [independent administrator procedure](../bootstrap/README.md) for the six run-specific user-assigned managed identities, federations and grants. The administrator uses a trusted checkout and a separate state account, with no administrator federation to Route66. Protect main, release tags and every workflow and write path that can obtain a token on those refs. Keep live access disabled if those controls are unavailable.
4. At the test group only, allow group and resource-list reads and the operations needed to create, read and delete the exact six targets. Include the SQL server administrator and Entra-only configuration permissions needed at creation and for readback. Check SQL database and firewall lists as well as resource reads. Verify the minimal role against Azure activity logs during the trial. Exclude provider registration, group changes, role assignments, identity management, service key listing and subscription-wide rights. Stop on an unexpected permission request.
5. Keep the existing private CI state container. Configure the [AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm) with OIDC and Entra Blob authentication through [init-ci.sh](init-ci.sh). Use the default workspace. Apply [Blob role conditions](https://learn.microsoft.com/en-us/azure/storage/blobs/storage-auth-abac-examples) to the approved path and list prefix. Verify state read, create, write, metadata and leases. Prove denied reads, writes, lists and leases against operator-owned neighbouring fixtures. If the backend needs broader privileges, stop and review storage isolation. The provisioning identity also needs read-only access to the separate bootstrap attestations. Never grant it access to the administrator's approval or state container.

The existing CI container uses the private prefix `route66/<lowercase-subscription-id>/`.

| Relative path | Purpose |
|---|---|
| `ci-<run-id>-<original-attempt>.tfstate` | Terraform creates a fresh blob for each deployment and locks it. Recovery reuses the original key. |
| `records/active.json` | Conditional reservation of one deployment. Records the repository and revision, region, approved network and administrator, expected IDs, backend fingerprint, apply progress, lineage when available and two-hour deadline. |
| `records/ci-<run-id>-<original-attempt>.json` | Completion evidence after the state, resource inventory and independent cleanup checks pass. |

Keep backend coordinates, state, plans, tokens, command output and raw test reports private. Review retention of empty state blobs and completed records with the backend owner. Preserve failed state and shared retention settings.

## GitHub Actions setup

Configure the following **repository secrets** outside source control. Restrict same-repository workflow authors and repository writers. The Azure workflows do not rely on deployment environment approvals.

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID`, `AZURE_RELEASE_CLIENT_ID` | Separate provisioning clients for trusted main and approved release tags |
| `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_TEST_RESOURCE_GROUP` | Approved directory, subscription and existing disposable test group |
| `TERRAFORM_STATE_RESOURCE_GROUP_NAME`, `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME`, `TERRAFORM_STATE_CONTAINER_NAME` | Existing CI backend coordinates |

Keep the sign-in proof app and its settings separate. Configure `NUGET_USER` only in the publishing environment as described in [release setup](../../../README.md#one-time-setup). Neither an Azure trial nor a PR needs publishing credentials.

Treat **repository variables** as public. Workflows can read them and [GitHub leaves their values visible in logs by default](https://docs.github.com/en/actions/concepts/workflows-and-actions/variables). Keep flags off until their prerequisites are verified.

| Variable | Value or activation condition |
|---|---|
| `ROUTE66_AZURE_LOCATION` | Region of the test group, default `westeurope` |
| `ROUTE66_BOOTSTRAP_ACCOUNT`, `ROUTE66_BOOTSTRAP_CONTAINER` | Separate administrator-managed account and shared attestation container |
| `ROUTE66_AZURE_SETUP_RUNNER`, `ROUTE66_AZURE_TEST_RUNNER` | Labels of isolated, disposable Linux runners with independently approved static egress. The default `ubuntu-24.04` label provides no egress guarantee. |
| `ROUTE66_SQL_SETUP_IPV4`, `ROUTE66_SQL_TEST_IPV4` | Approved public IPv4 addresses of those runners. Match the independent operator settings. The runner checks its address against both `api.ipify.org` and `checkip.amazonaws.com`. |
| `ROUTE66_PLAN_SQL_ADMIN_ID`, `ROUTE66_PLAN_SQL_ADMIN_LOGIN` | Use a synthetic nonzero UUID and a placeholder such as `route66-plan-only` for manual plan validation. Keep personal email addresses and real administrator identities out of these variables. Apply and live provisioning obtain the real administrator from the independent preparation record. |
| `ROUTE66_AZURE_RECOVERY_ENABLED` | Set to `true` first for manual destruction and scheduled reconciliation. Keep enabled during rollback. |
| `ROUTE66_AZURE_ENABLED` | Set to `true` for approved new deployments including live releases. |
| `ROUTE66_CI_SQL_SERVER` | Set to `true` only with approval for the [SQL Server container terms](https://go.microsoft.com/fwlink/?linkid=857698). Required for every live test. |
| `ROUTE66_RELEASE_SQL_SERVER` | Additional SQL Server opt-in for the protected release workflow, including prereleases. |

Allow two runners to run simultaneously. The candidate runner needs Docker with Linux containers, the ability to deny forwarded traffic to link-local metadata endpoints, access to the pinned images and package sources, and connectivity to the test services. Confirm DNS, TLS and network policy from each runner. If the approved IPs cannot be verified, block the run. Never widen the SQL rules to accommodate a changing runner address.

The [Terraform action](../../../.github/actions/validate-terraform/action.yml) runs all three mock suites in offline containers. The [offline integration action](../../../.github/actions/offline-integration/action.yml) runs the optional manual Docker profile. The [handoff action](../../../.github/actions/receive-azure-handoff/action.yml) installs the pinned encryption tool, verifies recipient and artifact metadata and passes only a digest back to its caller. Identity permissions, review decisions and cleanup jobs remain visible in the workflows.

## Local usage

From the repository root, use Terraform 1.16.6 with the committed locks, Python 3.11 or newer and age 1.4.0. The following checks use mock providers and no backend. Provider installation may need network access.

```sh
set -e
for root in deploy/azure/terraform deploy/azure/bootstrap deploy/azure/access; do
  terraform -chdir="$root" fmt -check -recursive
  terraform -chdir="$root" init -backend=false -input=false -lockfile=readonly
  terraform -chdir="$root" validate -no-color
  terraform -chdir="$root" test -no-color
done
python3 -B -m unittest discover -s build -p 'test_*.py'
```

For local library tests, [run both container jobs](../../../build/local-certification.md#reproduce-a-job). This CI root accepts only recorded CI deployment IDs. Keep personal demos on separate resources and outside both CI state and identity scopes. It exports no demo credentials.

## First authorised trial

Use the reviewed workflow on `main` after the [merge checks](#pr-execution-and-the-merge-check) and successful main push run. Confirm the exact commit and obtain approval for the trial. Never run privileged scripts from a PR checkout. The trial cannot create a release or publish packages.

1. Run [Azure CI preflight](../../../.github/workflows/azure-preflight.yml) on the reviewed trusted `main` revision. Require the immutable identity check, both synthetic handoff jobs and purge. Synthetic markers exercise the envelope, simulated renewal and rejection of invalid, expired and wrong-audience grants without logging into Azure. This consumes runner time.
2. Independently verify the [immutable GitHub subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) against the owner and repository IDs. The expected main subject is `repo:late4dtrain@<owner-id>/route66@<repository-id>:ref:refs/heads/main`, issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`. Confirm manual and release paths separately. Use only an exact approved `refs/tags/v…` for release trust. Never use a wildcard or generic PR subject.
3. After approval, verify the restricted grants, fixed egress and recovery access. Arrange the [bootstrap operator](../bootstrap/README.md) before starting. Run the recovery drill with a verified clean bootstrap record. On a new backend, the operator can reserve an approved unused drill ID and verify absence with `clean` before creating any bootstrap state. Never fabricate an attestation. Enable recovery, then approved manual deployments.
4. Dispatch the [live Terraform plan](../../../.github/workflows/terraform-azure-live-plan.yml) on `main`. Confirm the cloud plan job actually ran. It validates a fresh target without applying it. For a separately authorised teardown drill, [Terraform Azure apply](../../../.github/workflows/terraform-azure-apply.yml) requires `APPLY`, a new run ID and the prepared administrator. It leaves the resources in place. Coordinate immediate revocation and [destroy](../../../.github/workflows/terraform-azure-destroy.yml) with its original ID and `DESTROY`.
5. Dispatch [Integration tests](../../../.github/workflows/integration-tests.yml) on `main` with both Azure and SQL Server selected. Follow the live sequence below. Verify that an ordinary runtime identity cannot administer entities, access the backend or reach adjacent resources. Confirm a token from an earlier deployment cannot access a later one. Confirm no changes to neighbouring state and no remaining test resources.
6. Exercise denied access, a failed partial apply, interrupted grant and revocation, test failure, cancellation, lock contention, an interrupted runner and cleanup-only retry. Record alert delivery, recovery time and actual costs. Check duplicate events under controlled rollout. Keep release permissions disabled until independent acceptance. Never use a release tag as a trial.

## Live execution and evidence

Use the owner run ID, original attempt and exact candidate SHA for **both** operators. An operator approval is specific to one deployment. Do not reuse it for retries that create a new deployment.

| Stage | What must happen |
|---|---|
| Prepare | The [administrator](../bootstrap/README.md) reserves the deployment, prepares six managed identities and attests `prepared`. No federation or data role is needed at this stage. The trusted runner verifies the setup identity, approved IPs, empty group, fresh key and conditional reservation. |
| Provision | The [trusted job](../../../.github/workflows/azure-terraform.yml) reconstructs the pinned root from the trusted revision and checks the saved plan before applying. Confirm all six targets, SQL administrator, authentication settings, network rules, state and endpoints. |
| Grant | The administrator checks the actual targets, approves the exact temporary federations and four data-role assignments, then attests `active`. The [trusted access helper](../../../build/azure_access.py) exchanges OIDC assertions for audience-specific grants and runs the separate SQL setup, runtime and schema probes. |
| Test | The isolated runner executes the three stages below against the same approved commit. Inspect the verification and cleanup jobs together. |
| Revoke and destroy | Stop token issuance. The operator removes the deployment's federations, grants and identities and attests verified absence. The [recovery code](../../../build/azure_deployment.py) requires independent revocation before it can apply the checked destroy plan. Verify the six targets are gone, the group is empty and both records are clean. Verify handoff deletion independently. |

The [encrypted handoff](../../../build/azure_handoff.py) binds the recipient, repository, run, attempt, candidate and expiry to a versioned endpoint and token manifest. The runner checks artifact IDs, digests and size. The recipient key stays on the receiver. The test process can read its own short-lived grants and has outbound connectivity. Never include infrastructure tokens, OIDC assertions, SQL administrator credentials, refresh tokens, raw state or service keys. Keep the candidate off privileged runners and out of administrator checkouts.

The [launcher](../../../build/run_live_tests.py) starts a fresh non-root SDK container for each stage. It checks reports after the container stops. Require all of the following.

1. The isolated Service Bus management test passes with its dedicated namespace identity.
2. The full Release suite passes with live Service Bus delivery and Azure Tables plus SQL Server, PostgreSQL, MongoDB and RabbitMQ in containers. The [trusted verifier](../../../build/verify_azure_test_results.py) requires fresh results for every assembly with zero skips.
3. A fresh, separate run of the [SQL inventory](../../../build/container_sql.py) passes against the real Azure SQL database with the limited schema-test identity. Only the enumerated non-SQL provider rows may skip here. Their full-suite executions must pass.

Allow for identity propagation within each five-minute operator wait, a seven-minute recipient wait, a 25-minute envelope wait and a maximum ten-minute envelope lifetime after creation. The test executor stops before a grant expires. An expired handoff or insufficient token lifetime fails the run. The live job has a 60-minute limit. Each infrastructure job has 30 minutes, including time reserved for shutdown. Record elapsed time and require the complete lifecycle to fit the two-hour expiry.

### PR execution and the merge check

Require the following two strict checks on the latest proposed merge into `main`. Review their workflow definitions and actual jobs independently, particularly when a PR changes the checks themselves. Obtain independent approval on the final head and resolve outstanding review findings before merging.

1. [Component tests](../../../.github/workflows/component-tests.yml) must report **PR and main checks**. Human-authored, human-triggered changes in the same repository run `test`. Forks, bots and uncertain origins run `fork-components` in isolation. Only the unselected component path should skip. Require both `Containers (full)` and `Containers (azure-sql)` with verified results and cleanup.
2. [Terraform validation](../../../.github/workflows/terraform-azure-plan.yml) must report **validate**. It checks the disposable, bootstrap and access roots using mocked providers without backend access. This workflow is PR-only. Manual cloud planning has a separate entry point.

Immediately before merge, run the [evidence check](../../../build/release_gate.py) from a clean, trusted checkout of the current `main` using a read-authorised GitHub CLI session. Set `PR_NUMBER` to the open PR number. If the PR introduces this check and the base lacks `--pr`, independently review and pin the checker and its imported release helper first. Keep those reviewed files in an isolated directory outside the PR checkout. Invoke that copy by absolute path from the clean base checkout so the Git revision check still uses the real base. Never pass operator credentials to an unreviewed PR script.

```sh
export GITHUB_REPOSITORY=late4dtrain/route66
export GITHUB_REPOSITORY_ID="$(gh api repos/late4dtrain/route66 --jq '.id')"
python3 -B build/release_gate.py --pr "$PR_NUMBER"
```

Use branch rules where supported and enforce the same review manually where unavailable. Keep live access disabled until [enforceable protections](../readiness.md) are in place. The command checks evidence and does not merge. Block merge on missing, skipped, failed, stale or ambiguous required evidence. Guard the merge against head changes and repeat verification if the base moves. After merge, require a fresh `PR and main checks` result for the push to `main` with `test` and both container suites. A manual rerun on a different commit cannot supply that evidence.

### Prerelease and stable release tags

Both `v1.0.0-pre.1` and `v1.0.0` are examples of tags that can incur charges and publish publicly. Obtain separate approval for the version and publication of each. Protect the tag and approve [one exact federation](../federation.md) before creating it. Each tag must point to the exact reviewed merge commit on `main`. Never move or reuse a release tag.

The [release workflow](../../../.github/workflows/release.yml) verifies the PR and main evidence and runs a fresh live suite and cleanup using the release identity. A manual trial or an earlier tag on the same commit cannot substitute for this run. The workflow requires positive verification of the live result before packaging, verifies every package at the shared version, then rechecks the evidence before [NuGet publication](../../../README.md#release-workflow). Confirm revocation and retire the tag's separate provisioning access after cleanup.

Use **Re-run all jobs** for an authorised release retry. A partial retry can recover an interrupted deployment or remove a leftover artifact, but it cannot publish using live results from a previous attempt. Check the exact remote tag again. Stop and reconcile any packages already published before retrying.

## Migration and interrupted runs

1. Disable `ROUTE66_AZURE_ENABLED` to stop new deployments and suspend release tagging. Retain recovery access and `ROUTE66_AZURE_RECOVERY_ENABLED`. Treat unverified cleanup as billable. Preserve the original checkout, settings, backend, records and notifications.
2. Find `ci-<run-id>-<original-attempt>` in the provisioning summary or active record. Verify the repository and run, trusted and candidate revisions, backend fingerprint, creation time, ownership tags, expected IDs, lineage and lease state. A cleanup-only retry must use the original key and artifacts. Never force-unlock a lease. Confirm every writer has stopped with the backend owner.
3. Coordinate [independent revocation](../bootstrap/README.md#revoke-and-recover) even if provisioning failed, state is empty or the group appears empty. Check the entries in both stores. Stop on a missing, conflicting or unverified approval. Access tokens already issued may remain valid until expiry.
4. After the original owner run has completed, use **Terraform Azure destroy** on `main` with the original ID and `DESTROY`. Scheduled reconciliation runs at minutes 17 and 47 UTC each hour and checks overdue records after two hours. Schedules can be delayed. Monitor both stores separately and escalate unrecorded resources immediately.
5. Recovery verifies actual scope and ownership before importing any missing entry. Only proven targets of an attempted apply can be imported, with the SQL server before its children. A foreign database, an unexpected firewall rule or ambiguous ownership stops deletion. Never sweep by prefix, delete a group or discard failed state. Use the original trusted root for older deployments.
6. Require an empty test group, no managed resources in state, verified absence of all temporary identities, federations and grants, intact neighbouring infrastructure, purged recipient and envelope artifacts and reconciled completion records. The existing groups, backend and protected records remain. Investigate late resources, unconfirmed deletion or an outstanding lease before permitting new work.
