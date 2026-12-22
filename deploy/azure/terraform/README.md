# Temporary Azure test infrastructure

Use this runbook for the [live Azure checks](../../../plan/phase-9b-temporary-azure-pr-tests.md) on a PR, a prerelease or a stable release. **Every applicable check must pass before merge.** A release tag also requires a fresh live run before publication. Disabled or unavailable Azure access leaves the gate blocked. A container run, synthetic preflight or manual trial alone cannot satisfy it.

Keep new deployments off until the account owner approves the identities, access, network, spend and recovery procedure. All test data must be synthetic. An expiry tag records a deadline. It cannot stop charges.

## Operator setup

Run the [readiness audit](../readiness.md) to locate missing GitHub settings, branch safeguards and runner prerequisites. Prepare [exact Entra federation](../federation.md) separately for the main and release apps. Review the [provisioning access root](../access/README.md) and [shared backend conditions](../state-access.md) independently of the per-run [identity bootstrap](../bootstrap/README.md). Preparing files or passing mock tests does not create access.

The PR exposes **Azure prerequisites** even before the new default-branch coordinator is installed. It fails if live activation switches or static runner settings are missing. Its success means configuration was supplied. The separate live integration status must still pass. The coordinator ignores post-merge pushes to main, whose component build is verified by the release gate.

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
| `records/active.json` | Conditional reservation of one deployment. Records the repository, PR, trusted and candidate revisions, region, approved network and administrator, expected IDs, backend fingerprint, apply progress, lineage when available and two-hour deadline. |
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

Configure these **repository variables**. Keep flags off until their prerequisites are verified.

| Variable | Value or activation condition |
|---|---|
| `ROUTE66_AZURE_LOCATION` | Region of the test group, default `westeurope` |
| `ROUTE66_AZURE_MAINTAINERS` | Comma-separated human GitHub logins. Provide an independent reviewer for sensitive changes. |
| `ROUTE66_BOOTSTRAP_ACCOUNT`, `ROUTE66_BOOTSTRAP_CONTAINER` | Separate administrator-managed account and shared attestation container |
| `ROUTE66_AZURE_SETUP_RUNNER`, `ROUTE66_AZURE_TEST_RUNNER` | Labels of isolated, disposable Linux runners with independently approved static egress. The default `ubuntu-24.04` label provides no egress guarantee. |
| `ROUTE66_SQL_SETUP_IPV4`, `ROUTE66_SQL_TEST_IPV4` | Approved public IPv4 addresses of those runners. Match the independent operator settings. The runner checks its address against both `api.ipify.org` and `checkip.amazonaws.com`. |
| `ROUTE66_PLAN_SQL_ADMIN_ID`, `ROUTE66_PLAN_SQL_ADMIN_LOGIN` | Entra object ID and login for manual plan validation. Apply and live provisioning obtain the real administrator from the independent preparation record. |
| `ROUTE66_AZURE_RECOVERY_ENABLED` | Set to `true` first for manual destruction and scheduled reconciliation. Keep enabled during rollback. |
| `ROUTE66_AZURE_ENABLED` | Set to `true` for approved new deployments including live releases. |
| `ROUTE66_CI_SQL_SERVER` | Set to `true` only with approval for the [SQL Server container terms](https://go.microsoft.com/fwlink/?linkid=857698). Required for every live test. |
| `ROUTE66_AZURE_PR_ENABLED` | Set to `true` only after trial and recovery evidence is accepted. Required for automatic PR certification. |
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

**First adoption requires independent planning.** The PR coordinator runs from the default branch. An older `main` cannot prove the new workflow and access model simply because the PR contains them. If the trusted coordinator cannot produce the required evidence, block the merge and escalate to the maintainers for a separately reviewed rollout. Never run privileged scripts from the candidate, post a substitute status or merge first to obtain proof later.

1. Run [Azure CI preflight](../../../.github/workflows/azure-preflight.yml) on the reviewed trusted `main` revision. Require the immutable identity check, both synthetic handoff jobs and purge. Synthetic markers exercise the envelope, simulated renewal and rejection of invalid, expired and wrong-audience grants without logging into Azure. This consumes runner time.
2. Independently verify the [immutable GitHub subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) against the owner and repository IDs. The expected main subject is `repo:late4dtrain@<owner-id>/route66@<repository-id>:ref:refs/heads/main`, issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`. Confirm manual and release paths separately. Use only an exact approved `refs/tags/v…` for release trust. Never use a wildcard or generic PR subject.
3. After approval, verify the restricted grants, fixed egress and recovery access. Arrange the [bootstrap operator](../bootstrap/README.md) before starting. Run the recovery drill with a verified clean bootstrap record. On a new backend, the operator can reserve an approved unused drill ID and verify absence with `clean` before creating any bootstrap state. Never fabricate an attestation. Enable recovery, then approved manual deployments. Keep automatic PR deployment off during trials.
4. Dispatch [Terraform Azure plan](../../../.github/workflows/terraform-azure-plan.yml) on `main`. Confirm the cloud plan job actually ran. It validates a fresh target without applying it. For a separately authorised teardown drill, [Terraform Azure apply](../../../.github/workflows/terraform-azure-apply.yml) requires `APPLY`, a new run ID and the prepared administrator. It leaves the resources in place. Coordinate immediate revocation and [destroy](../../../.github/workflows/terraform-azure-destroy.yml) with its original ID and `DESTROY`.
5. Dispatch [Integration tests](../../../.github/workflows/integration-tests.yml) on `main` with both Azure and SQL Server selected. Follow the live sequence below. Verify that an ordinary runtime identity cannot administer entities, access the backend or reach adjacent resources. Confirm a token from an earlier deployment cannot access a later one. Confirm no changes to neighbouring state and no remaining test resources.
6. Exercise denied access, a failed partial apply, interrupted grant and revocation, test failure, cancellation, lock contention, an interrupted runner and cleanup-only retry. Record alert delivery, recovery time and actual costs. Check duplicate events and rapid revisions under controlled rollout. Enable PR admission only after independent acceptance. Never use a release tag as a trial.

## Live execution and evidence

Use the owner run ID, original attempt and exact candidate SHA for **both** operators. An operator approval is specific to one deployment. Do not reuse it for retries that create a new deployment.

| Stage | What must happen |
|---|---|
| Prepare | The [administrator](../bootstrap/README.md) reserves the deployment, prepares six managed identities and attests `prepared`. No federation or data role is needed at this stage. The trusted runner verifies the setup identity, approved IPs, empty group, fresh key and conditional reservation. |
| Provision | The [trusted job](../../../.github/workflows/azure-terraform.yml) reconstructs the pinned root from the trusted revision. It checks the saved plan and rechecks PR eligibility before applying. Confirm all six targets, SQL administrator, authentication settings, network rules, state and endpoints. |
| Grant | The administrator checks the actual targets, approves the exact temporary federations and four data-role assignments, then attests `active`. The [trusted access helper](../../../build/azure_access.py) exchanges OIDC assertions for audience-specific grants and runs the separate SQL setup, runtime and schema probes. |
| Test | The isolated runner executes the three stages below against the same candidate. The status writer receives only verified results. |
| Revoke and destroy | Stop token issuance. The operator removes the deployment's federations, grants and identities and attests verified absence. The [recovery code](../../../build/azure_deployment.py) requires independent revocation before it can apply the checked destroy plan. Verify the six targets are gone, the group is empty and both records are clean. Verify handoff deletion independently. |

The [encrypted handoff](../../../build/azure_handoff.py) binds the recipient, repository, run, attempt, candidate and expiry to a versioned endpoint and token manifest. The runner checks artifact IDs, digests and size. The recipient key stays on the receiver. The test process can read its own short-lived grants and has outbound connectivity. Never include infrastructure tokens, OIDC assertions, SQL administrator credentials, refresh tokens, raw state or service keys. Keep the candidate off privileged runners and out of administrator checkouts.

The [launcher](../../../build/run_live_tests.py) starts a fresh non-root SDK container for each stage. It checks reports after the container stops. Require all of the following.

1. The isolated Service Bus management test passes with its dedicated namespace identity.
2. The full Release suite passes with live Service Bus delivery and Azure Tables plus SQL Server, PostgreSQL, MongoDB and RabbitMQ in containers. The [trusted verifier](../../../build/verify_azure_test_results.py) requires fresh results for every assembly with zero skips.
3. A fresh, separate run of the [SQL inventory](../../../build/container_sql.py) passes against the real Azure SQL database with the limited schema-test identity. Only the enumerated non-SQL provider rows may skip here. Their full-suite executions must pass.

Allow for identity propagation within each five-minute operator wait, a seven-minute recipient wait, a 25-minute envelope wait and a maximum ten-minute envelope lifetime after creation. The test executor stops before a grant expires. An expired handoff or insufficient token lifetime fails the run. The live job has a 60-minute limit. Each infrastructure job has 30 minutes, including time reserved for shutdown. Record elapsed time and require the complete lifecycle to fit the two-hour expiry.

### PR execution and the merge check

Every PR needs [Component tests](../../../.github/workflows/component-tests.yml) and [Terraform validation](../../../.github/workflows/terraform-azure-plan.yml). Require `test`, `Containers (full)`, `Containers (azure-sql)`, `validate` and `Azure prerequisites` on the final revision. Terraform validation must pass before spending and again before the live success status. The Azure [coordinator](../../../.github/workflows/azure-pr-tests.yml) uses GitHub metadata from the latest Component tests attempt. It does not execute candidate artifacts on the privileged runner.

When admission fails, the coordinator can post a failure only after identifying the current same-repository head. A missing status also blocks the merge. A green offline workflow cannot override either result.

- Use an open, mergeable, non-draft PR from a trusted branch in this repository into `main`. The author, actor and rerun initiator must pass the [maintainer checks](../../../build/azure_pr.py). For external contributions, promote reviewed changes onto a trusted branch and run the full checks there.
- Obtain independent approval on the exact head for sensitive changes, including workflows, build inputs and infrastructure. If approval arrives later, rerun all Component tests jobs. A stale coordinator rerun cannot certify a different candidate.
- Require `Route66 / Azure integration` on the current head. Follow its run URL and verify the trusted pending and success statuses, the PR number, both full SHAs in `PR <number> base <sha> merge <sha>` and the triggering component run and attempt in the report job. Check provisioning, all tests, cleanup, purge and final verification. A successful job on an older base is stale even if the PR head did not change.

Immediately before merge, run the [evidence check](../../../build/release_gate.py) from a clean, trusted checkout of the current `main` using a read-authorised GitHub CLI session. Set `PR_NUMBER` to the open PR number.

```sh
export GITHUB_REPOSITORY=late4dtrain/route66
export GITHUB_REPOSITORY_ID="$(gh api repos/late4dtrain/route66 --jq '.id')"
python3 -B build/release_gate.py --pr "$PR_NUMBER"
```

Require branch rules where supported and enforce the same review manually where unavailable. This command checks evidence and does not merge. Check all other applicable workflows and outstanding reviews. Block merge on missing, skipped, failed, stale or ambiguous required evidence. Guard the merge against head changes and repeat verification if the base moves. Use a fresh revision when the prior successful Azure result is no longer bound to the latest component run.

For **both prereleases and stable releases**, the [release workflow](../../../.github/workflows/release.yml) requires the exact merged commit on `main`, the tested tree, successful pre-merge evidence and the passing Component tests push run on that merge commit. The workflow rechecks the evidence after packaging. It runs live integration and cleanup again under the separately approved tag identity. Only then can packing, verification and [NuGet publication](../../../README.md#release-workflow) proceed. A tag can incur charges and publish publicly. Obtain separate approval for the version and publication.

## Migration and interrupted runs

1. Disable `ROUTE66_AZURE_PR_ENABLED` and `ROUTE66_AZURE_ENABLED` to stop new spending. Retain recovery access and `ROUTE66_AZURE_RECOVERY_ENABLED`. Treat unverified cleanup as billable. Preserve the original checkout, settings, backend, records and notifications.
2. Find `ci-<run-id>-<original-attempt>` in the provisioning summary or active record. Verify the repository and run, trusted and candidate revisions, backend fingerprint, creation time, ownership tags, expected IDs, lineage and lease state. A cleanup-only retry must use the original key and artifacts. Never force-unlock a lease. Confirm every writer has stopped with the backend owner.
3. Coordinate [independent revocation](../bootstrap/README.md#revoke-and-recover) even if provisioning failed, state is empty or the group appears empty. Check the entries in both stores. Stop on a missing, conflicting or unverified approval. Access tokens already issued may remain valid until expiry.
4. After the original owner run has completed, use **Terraform Azure destroy** on `main` with the original ID and `DESTROY`. Scheduled reconciliation runs at minutes 17 and 47 UTC each hour and checks overdue records after two hours. Schedules can be delayed. Monitor both stores separately and escalate unrecorded resources immediately.
5. Recovery verifies actual scope and ownership before importing any missing entry. Only proven targets of an attempted apply can be imported, with the SQL server before its children. A foreign database, an unexpected firewall rule or ambiguous ownership stops deletion. Never sweep by prefix, delete a group or discard failed state. Use the original trusted root for older deployments.
6. Require an empty test group, no managed resources in state, verified absence of all temporary identities, federations and grants, intact neighbouring infrastructure, purged recipient and envelope artifacts and reconciled completion records. The existing groups, backend and protected records remain. Investigate late resources, unconfirmed deletion or an outstanding lease before permitting new work.
