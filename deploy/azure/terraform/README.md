# Temporary Azure test infrastructure

Follow the [live testing plan](../../../plan/phase-9b-standard-github-runners.md). PRs and ordinary pushes to `main` run without Azure access. A protected version tag requests a public release. All live checks and cleanup run automatically after one-time setup.

| Trigger | Required evidence |
|---|---|
| Pull request | Component checks, both container suites and offline Terraform validation on the proposed merge |
| Push to `main` | Component checks and both container suites on the exact pushed commit |
| Manual [Integration tests](../../../.github/workflows/integration-tests.yml) on `main` | Offline by default. Selecting Azure requires the full live suite and verified teardown. Neither path publishes. |
| Prerelease or stable release tag | PR and main evidence, fresh live tests and cleanup for this attempt, verified packages and a final evidence check before publication |

## Operator setup

Keep new deployments disabled until the owner approves the access, network, budget and recovery procedure. Agree the charge limits, alerts, retry policy and cleanup contact. Include traffic, retained state and versions, storage transactions and artifacts. Monitor active deployments independently of Actions. Expiry tags cannot stop charges. Use synthetic data only.

1. Review [GitHub readiness](../readiness.md), protect `main`, release tags and workflow changes, and prove the [exact immutable OIDC subjects](../federation.md). Use separate provisioning applications for main and the `azure-release` environment. Leave the proof app unchanged.
2. From an independent administrator workstation, review [provisioning permissions](../access/README.md) and [conditional Blob access](../state-access.md) for each app before enabling it. Exclude provider registration, group changes, role writes, identity management, service key lookup and subscription-wide permissions. Prove out-of-scope denials. Never run administrator Terraform in GitHub.
3. Set up the [six reusable managed identities](../bootstrap/README.md) once. Use the audited inventory for SQL setup, runtime and schema testing, Service Bus delivery and administration, and Tables. Trusted setup keeps the SQL administrator token. Only the test identities receive the required data access, with SQL users confined to the disposable database. Review inherited and group-based permissions independently. The workflow rechecks the expected group assignments and role definitions during use and cleanup.
4. Enable recovery before admitting an approved [manual rehearsal](#first-authorised-trial). Keep release-specific access disabled until the owner verifies the setup. Normal runs need no administrator, grant changes, approval files or separate operator storage.

## State and prerequisites

Reserve exactly three distinct existing resource groups for state, reusable managed identities and the dedicated empty test scope. The existing private state container holds both administrator and CI state under separate prefixes. No fourth group, new storage account or extra container is required for the backend. Confirm the region, policy, quotas and SQL tier. Have the subscription administrator register `Microsoft.ServiceBus`, `Microsoft.Storage`, `Microsoft.Sql` and `Microsoft.ManagedIdentity`.

The [disposable root](main.tf) creates exactly six resources in the test group and preserves the group itself. Keep unrelated resources out of the group for the lifetime of the grants.

| Target | Boundary |
|---|---|
| Service Bus namespace | Standard with topics and subscriptions, TLS 1.2 and local authentication disabled |
| Storage account for Tables | StorageV2, Standard LRS, HTTPS and TLS 1.2, anonymous blob and shared key access disabled |
| SQL logical server | [Entra-only authentication](https://learn.microsoft.com/en-us/azure/azure-sql/database/authentication-azure-ad-only-authentication?view=azuresql) from creation, TLS 1.2 and the dedicated setup identity as administrator |
| SQL database | `route66_tests`, Basic tier, 2 GB ceiling, local backup redundancy |
| Two SQL firewall rules | `route66-setup` and `route66-test`, each admitting its own observed public IPv4 address only |

Names bind the subscription, original deployment ID and exact version tag or `manual` marker. The namespace and SQL server include a shortened release label. All three parent names share a deterministic 20-hex suffix. Repeating a version with a new attempt changes the targets. The [plan guard](../../../build/azure_plan.py) checks pinned providers, identity, names, scope, authentication, network rules and eight [outputs](outputs.tf) covering four resource IDs, three endpoints and the database name. The [inventory check](../../../build/azure_scope.py) verifies actual settings. Prove the AzAPI and AzureRM paths without key reads in the trial.

Use [init-ci.sh](init-ci.sh), the default workspace and the [AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm) with OIDC and Entra Blob data-plane authentication. Both provisioners share `route66/<lowercase-subscription-id>/` so main can recover a release. Condition reads, writes and prefix lists. Prove lease and metadata operations, denial of deletion, root listing and access to neighbouring paths.

| Relative path under the CI prefix | Purpose |
|---|---|
| `ci-<run-id>-<original-attempt>.tfstate` | One locked state per attempt. Recovery uses the original key. |
| `records/active.json` | Conditional reservation, run and revision, exact release, original addresses, administrator identity, expected targets, backend fingerprint, apply status, lineage, expiry and reuse deadline |
| `records/ci-<run-id>-<original-attempt>.json` | Completion evidence after resource absence and baseline verification |
| `records/guards/<reuse-after>-ci-<run-id>-<original-attempt>.json` | Persisted before issuing data tokens. A list of all guard names supplies the latest safe reuse deadline. |

Reserve `route66-admin/<lowercase-subscription-id>/bootstrap.tfstate`, `access-main.tfstate` and `access-release.tfstate` under that same administrator prefix for the administrator alone. Require [explicit denial tests](../state-access.md#prove-the-boundary-before-activation) for both CI apps before use. Keep state, plans, logs, raw reports, token material and coordinates private. Retain guard and completion records, including after failures. Never truncate history to bypass a lock or deadline.

## GitHub Actions setup

Use the following **repository secrets**. Limit workflow authors and writers. Connection strings, storage keys, client secrets and personal credentials have no place here.

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID` | Dedicated main provisioning client for rehearsal and recovery |
| `AZURE_RELEASE_CLIENT_ID` | Separate release provisioning client forwarded as `AZURE_CLIENT_ID` only on the tag path |
| `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_TEST_RESOURCE_GROUP` | Approved directory, subscription and dedicated test group |
| `TERRAFORM_STATE_RESOURCE_GROUP_NAME`, `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME`, `TERRAFORM_STATE_CONTAINER_NAME` | Existing private backend coordinates |
| `ROUTE66_AZURE_IDENTITIES` | Audited JSON inventory of six roles, each containing `name`, `client` and `principal`. Obtain it from the [bootstrap audit](../bootstrap/README.md). |

Configure `azure-release` and `nuget` as [tag-only environments](../readiness.md#check-repository-settings) without administrator bypass or per-run approvals. Keep `NUGET_USER` only in `nuget`. See [release setup](../../../README.md#one-time-setup).

Treat repository variables as public. The switches require lowercase `true`.

| Variable | Activation condition |
|---|---|
| `ROUTE66_AZURE_LOCATION` | Required for new live deployments. Use the Azure region code, such as `uksouth`. |
| `ROUTE66_AZURE_RECOVERY_ENABLED` | Enable first for manual destruction and scheduled reconciliation. Keep enabled during rollback. |
| `ROUTE66_AZURE_ENABLED` | Enable new deployments after permission and spend approval. Applies to live manual runs and tags. |
| `ROUTE66_CI_SQL_SERVER` | Requires acceptance of the [SQL Server container terms](https://go.microsoft.com/fwlink/?linkid=857698) for live runs |
| `ROUTE66_RELEASE_SQL_SERVER` | Additional SQL Server opt-in for both tag paths |

Allow two [standard hosted Ubuntu jobs](../readiness.md#verify-actual-runners) to run concurrently. The [handoff action](../../../.github/actions/receive-azure-handoff/action.yml) uses ephemeral encryption keys. The test VM needs Docker, pinned images, package sources and service connectivity. Keep cloud metadata, OIDC, service keys and administrator tokens inaccessible to candidate code.

### Select the workload region

Use stable group names such as `rg-route66-ci` and `rg-route66-identities` for new setups. Existing groups can keep their names. [The group's location stores its metadata](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/overview#resource-groups). Service Bus, temporary storage and the SQL server use the selected workload region. The database inherits its server's location. Leave the identity inventory, group IDs, role assignments and backend unchanged.

1. Disable new admissions. Verify the previous deployment's cleanup and artifact removal. Keep recovery enabled for any open record.
2. Check policy, data residency, pricing and service availability. As an administrator, check the subscription's [SQL capabilities](https://learn.microsoft.com/en-us/rest/api/sql/capabilities/list-by-location?view=rest-sql-2023-08-01) for the selected location, server version 12.0 and Basic edition. A region listed as `Visible` with a provisioning restriction requires [region access](https://learn.microsoft.com/en-us/azure/azure-sql/database/quota-increase-request?view=azuresql#enable-subscription-access-to-a-region) or a different approved region. No subscription-wide read grant is required for CI.
3. Set the repository Actions variable `ROUTE66_AZURE_LOCATION`. Verify recovery before enabling another approved run. Live admission rejects missing or malformed values. Offline tests need no region.

Cleanup, including scheduled recovery, uses the original record's region and trusted Terraform revision even if the variable changes or disappears. The backend prefix, original scope fingerprint and identity reuse deadlines remain in force across changes. Do not edit old records to switch regions.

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

Use the reviewed `main` revision after the [merge checks](#pr-execution-and-the-merge-check) and its successful main push. Never use privileged credentials from a PR checkout. Keep publication disabled throughout the trial.

1. Dispatch [Azure CI preflight](../../../.github/workflows/azure-preflight.yml) on main. Require immutable claim verification, both address checks, the synthetic encrypted exchange and confirmed artifact purge. This exercises the runners without signing in to Azure. Verify the release subject separately in a controlled nonpublishing check.
2. Confirm the [state and access drills](../state-access.md#prove-the-boundary-before-activation) and recovery contacts. Enable recovery first. Run [Terraform Azure destroy](../../../.github/workflows/terraform-azure-destroy.yml) on protected `main` with **Check recovery** selected and both text fields blank. Require the check job and manual result to pass with `Verified Azure operation check`. This verifies the same empty baseline as a scheduled sweep, including group inventory, state history and role assignments. An open record fails the check even after expiry. It cannot run Terraform, write records or delete resources. A successful check does not establish schedule delivery. Keep the schedule enabled and monitor it independently. Run [manual readiness](../readiness.md#check-repository-settings) after activation.
3. Dispatch [Integration tests](../../../.github/workflows/integration-tests.yml) on main with both Azure and SQL Server selected. Require the complete execution below. Check the activity logs against the approved role definitions. Prove Service Bus administration works through the data plane and that delivery alone cannot administer entities. Confirm denial of neighbouring resources, state and unintended SQL operations.
4. Exercise interrupted apply, failed tests, cancellation, a stale handoff, lock contention, a lost runner and cleanup on a different VM. Confirm that an unexpired reuse guard blocks a new run and that an old token cannot reach a later deployment. Verify automatic and manual recovery, alert delivery, remaining resources and actual costs. Never create a real release tag as a trial.

## Live execution and evidence

The workflows serialize live tests and recovery across refs. Each attempt has one original ID, one tested revision and one release label. Inspect the [trusted lifecycle](../../../.github/workflows/azure-terraform.yml), [test jobs](../../../.github/workflows/integration-tests.yml) and final verdict together.

1. **Observe and reserve.** The two VMs establish separate ephemeral keys. The trusted test harness returns its encrypted public IPv4 observation before candidate execution. The setup job checks both addresses, expected identities, previous completion, guard deadlines, empty group and fresh state key, then reserves the deployment.
2. **Provision.** Reconstruct the pinned root from the trusted revision, check the saved create plan and apply exactly those changes. Confirm all six resources, the administrator, auth settings, SQL rules and exact endpoints. There is no standalone live apply path.
3. **Issue and verify.** Persist the reuse deadline before exchanging assertions for short-lived grants. The [access helper](../../../build/azure_access.py) runs trusted SQL setup, runtime and schema probes. SQL checks the observed client address. The [encrypted handoff](../../../build/azure_handoff.py) binds the original request, run, attempt, candidate, recipient, release targets and expiry. Require matching artifact metadata, digests and sizes. Reject changed or shared addresses and stale packets. Only test grants cross to the test VM. The test process can read those grants and has outbound connectivity.
4. **Test.** The trusted test-side SQL probe checks its own route. The [launcher](../../../build/run_live_tests.py) uses a fresh non-root SDK container per stage. The [verifier](../../../build/verify_azure_test_results.py) inspects fresh results after each container stops. Require all stages below.
5. **Destroy and verify.** Attempt cleanup on success, failure and cancellation, including partial provisioning. Require an empty test group and empty managed state, unchanged role baseline, intact token guards, matching completion record and confirmed removal of the setup, recipient and envelope artifacts. Delete ephemeral private keys on their own VMs. A failed test still blocks release after successful cleanup.

| Test stage | Required evidence |
|---|---|
| Management | The isolated Service Bus administration test passes with its dedicated identity. |
| Full | Every assembly passes without skips using live Service Bus delivery and Azure Tables plus SQL Server, PostgreSQL, MongoDB and RabbitMQ in containers. |
| Azure SQL | A fresh run of the [SQL inventory](../../../build/container_sql.py) passes against the real database with the limited schema identity. Only enumerated non-SQL provider rows may skip here. Their full-suite executions must pass. |

Allow seven minutes each for setup and recipient artifacts, up to 25 minutes for the response and at most ten minutes of response validity. Infrastructure jobs have 30 minutes each and tests have 60 minutes. Every grant must remain valid through its use. Deployment expiry is two hours from reservation. These limits can fail an attempt before the job timeout.

**Identity reuse is a separate deadline.** The [deployment controller](../../../build/azure_deployment.py) reserves ten minutes of issuance, a maximum two-hour token lifetime and five minutes of clock margin before issuing tokens. Teardown proceeds immediately. The current release can proceed after verified success. A later deployment is refused until the latest recorded deadline, even when the test group is empty. A verified deferral delivers an encrypted refusal with no credentials so the receiver can exit promptly. No resource cleanup is needed for that exact unreserved attempt. Incomplete or conflicting evidence still requires recovery. Purge covers all handoffs from this run, including earlier attempts. Respect the reported UTC time and restart the full workflow only after it passes. Never delete guard records or weaken expiry checks.

### PR execution and the merge check

Require the following two strict checks on the latest proposed merge into `main`. Review their workflow definitions and actual jobs independently, particularly when a PR changes the checks themselves. Resolve outstanding findings before merging. Require independent approval of the final head except for the [temporary solo rehearsal](../readiness.md#temporary-solo-rehearsal). A revision merged under that exception is for manual testing only. Never tag it for a prerelease or stable release, even after restoring the normal review rules.

1. [Component tests](../../../.github/workflows/component-tests.yml) must report **PR and main checks**. Human-authored, human-triggered changes in the same repository run `test`. Forks, bots and uncertain origins run `fork-components` in isolation. Only the unselected component path should skip. Require both `Containers (full)` and `Containers (azure-sql)` with verified results and cleanup.
2. [Terraform validation](../../../.github/workflows/terraform-azure-plan.yml) must report **validate**. It checks the disposable, bootstrap and access roots using mocked providers without backend access. This workflow is PR-only.

Immediately before merge, run the [evidence check](../../../build/release_gate.py) from a clean, trusted checkout of the current `main` using a read-authorised GitHub CLI session. Set `PR_NUMBER` to the open PR number. If the PR introduces this check and the base lacks `--pr`, independently review and pin the checker and its imported release helper first. Keep those reviewed files in an isolated directory outside the PR checkout. Invoke that copy by absolute path from the clean base checkout so the Git revision check still uses the real base. Never pass operator credentials to an unreviewed PR script.

```sh
export GITHUB_REPOSITORY=late4dtrain/route66
export GITHUB_REPOSITORY_ID="$(gh api repos/late4dtrain/route66 --jq '.id')"
python3 -B build/release_gate.py --pr "$PR_NUMBER"
```

Use branch rules where supported and enforce the same review manually where unavailable. Keep live access disabled until [enforceable protections](../readiness.md) are in place. The command checks evidence and does not merge. Block merge on missing, skipped, failed, stale or ambiguous required evidence. Guard the merge against head changes and repeat verification if the base moves. After merge, require a fresh `PR and main checks` result for the push to `main` with `test` and both container suites. A manual rerun on a different commit cannot supply that evidence.

### Prerelease and stable release tags

Both `v1.0.0-pre.1` and `v1.0.0` illustrate tags that can incur charges and publish publicly. After one-time activation, creation of a new protected tag requests release of the exact reviewed merge commit on `main`. Never move or reuse a tag. The [release app](../federation.md) trusts the restricted `azure-release` environment. The pipeline checks the exact tag and revision on every attempt.

The [release workflow](../../../.github/workflows/release.yml) validates the version and PR and main evidence, then requires a fresh live suite and cleanup. Neither a manual trial nor an earlier tag can supply this result. Only a positive verdict permits packaging. Verify the complete package set at the shared version, recheck the original tag and evidence and require matching package bytes before [NuGet sign-in](../../../README.md#release-workflow). There is no per-run approval or manual publication override.

For a retry, verify cleanup, the identity reuse deadline and exact remote tag first. Reconcile any packages already published. Use **Re-run all jobs** so the attempt gets a fresh deployment and package artifact. A cleanup-only retry cannot publish using earlier live results.

## Migration and interrupted runs

1. Turn off `ROUTE66_AZURE_ENABLED` and suspend new release tags. Keep `ROUTE66_AZURE_RECOVERY_ENABLED`, main recovery permissions, original settings and monitoring available. Treat unresolved resources as billable. Before changing identity, naming or backend schemes, drain previous deployments with their original trusted code and state. Never adopt unrelated or legacy state.
2. Locate `ci-<run-id>-<original-attempt>` in the provisioning summary or active record. Verify repository, original run, revisions, release label, region, addresses, backend fingerprint, expected IDs, ownership tags, lineage and lease. Confirm all writers have stopped. Never force-unlock. Preserve the original key and guard history. Missing state alone cannot prove cleanup.
3. After the original workflow completes, dispatch [Terraform Azure destroy](../../../.github/workflows/terraform-azure-destroy.yml) on `main`. Explicitly select **Destroy deployment**, supply that original `deployment_id` and set `confirmation` to `DESTROY`. API and CLI callers must also supply `operation=Destroy deployment`. Scheduled recovery runs at minutes 17 and 47 UTC each hour and checks overdue deployments after two hours. Schedules may be delayed or disabled after inactivity. Verify the schedule before a release window. Escalate a failed sweep or unrecorded resource immediately.
4. [Recovery](../../../build/azure_deployment.py) uses the original record and addresses even on another VM. No additional SQL route is required. Only proven targets from an attempted apply can be imported, with the SQL server before its children. A foreign database, unexpected rule or ambiguous owner blocks deletion. Never sweep by prefix, delete a group or discard failed state.
5. Verify zero managed resources in state, an empty test group, matching clean records, retained guards, unchanged standing identity baseline and unaffected neighbouring resources. Confirm handoff purge separately on the original run. A successful infrastructure recovery alone cannot prove artifact cleanup. Reconcile missing records, outstanding leases, late operations and failed artifact deletion before resuming.
6. Keep the three existing groups, reusable identities and both state prefixes. For long idle periods, suspend periodic checks only after verifying no resources or outstanding runs. For retirement, wait for issued tokens to expire and withdraw [identity grants](../bootstrap/README.md#reuse-and-recovery) and [provisioning access](../access/README.md#revocation) separately after reconciliation.
