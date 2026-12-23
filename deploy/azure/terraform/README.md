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
2. From an independent administrator workstation, review [provisioning permissions](../access/README.md) and [conditional Blob access](../state-access.md) for each app before enabling it. Exclude provider registration, group changes, role writes, identity management, service key lookup and subscription-wide permissions. Prove out-of-scope denials. Manage IAM directly in Azure.
3. Set up the [three reusable managed identities](../bootstrap/README.md) once. Use the audited inventory for Service Bus delivery, administration and Tables. The ACI group has no Azure identity. Review inherited and group-based permissions independently. The workflow rechecks the expected group assignments and role definitions during use and cleanup.
4. Enable recovery before admitting an approved [manual rehearsal](#first-authorised-trial). Keep release-specific access disabled until the owner verifies the setup. Normal runs need no administrator, grant changes, approval files or separate operator storage.

## State and prerequisites

Reserve exactly three distinct existing resource groups for state, reusable managed identities and the dedicated empty test scope. The existing private state container holds both administrator and CI state under separate prefixes. No fourth group, new storage account or extra container is required for the backend. Confirm the region, policy, quotas and ACI sizing. Have the subscription administrator register `Microsoft.ServiceBus`, `Microsoft.Storage`, `Microsoft.ContainerInstance` and `Microsoft.ManagedIdentity`.

The [Terraform root](main.tf) creates two native services. The [ACI controller](../../../.github/scripts/azure_aci.py) uses ARM for the group so disposable passwords and transfer URLs never enter Terraform state.

| Target | Boundary |
|---|---|
| Service Bus namespace | Standard with topics and subscriptions, TLS 1.2 and local authentication disabled |
| Storage account for Tables | StorageV2, Standard LRS, HTTPS and TLS 1.2, anonymous blob and shared key access disabled |
| ACI group | Linux x64, SQL Server 2022, PostgreSQL 17, RabbitMQ 4.4, MongoDB 7 replica set and .NET SDK. 7 vCPU and 13 GB total. No public ports, attached identity or persistent volumes. |

The namespace and ACI group include a shortened release label or manual marker. All three names share a 20-hex suffix derived from the subscription, attempt and exact label. The [plan guard](../../../.github/scripts/azure_plan.py) checks three IDs and two endpoints. Verify ownership against the original revision, region and attempt.

Use [init-ci.sh](init-ci.sh), the default workspace and the [AzureRM backend](https://developer.hashicorp.com/terraform/language/backend/azurerm) with OIDC and Entra Blob data-plane authentication. Both provisioners share `route66/<lowercase-subscription-id>/` so main can recover a release. Condition reads, writes and prefix lists. Prove lease and metadata operations, denial of deletion, root listing and access to neighbouring paths.

| Relative path under the CI prefix | Purpose |
|---|---|
| `ci-<run-id>-<original-attempt>.tfstate` | One locked state per attempt. Recovery uses the original key. |
| `records/active.json` | Conditional reservation, run and revision, exact release, expected targets, backend fingerprint, apply status, lineage, expiry and reuse deadline |
| `records/ci-<run-id>-<original-attempt>.json` | Completion evidence after resource absence and baseline verification |
| `records/guards/<reuse-after>-ci-<run-id>-<original-attempt>.json` | Persisted before issuing data tokens. A list of all guard names supplies the latest safe reuse deadline. |

Direct IAM requires no administrator Terraform state. Keep legacy paths `route66-admin/<lowercase-subscription-id>/bootstrap.tfstate`, `access-main.tfstate` and `access-release.tfstate` under that same administrator prefix for the administrator alone. Require [explicit denial tests](../state-access.md#prove-the-boundary-before-activation) for both CI apps before use. Keep state, plans, logs, raw reports, token material and coordinates private. Retain guard and completion records, including after failures. Never truncate history to bypass a lock or deadline.

## GitHub Actions setup

Use the following **repository secrets**. Limit workflow authors and writers. Connection strings, storage keys, client secrets and personal credentials have no place here.

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID` | Dedicated main provisioning client for rehearsal and recovery |
| `AZURE_RELEASE_CLIENT_ID` | Separate release provisioning client forwarded as `AZURE_CLIENT_ID` only on the tag path |
| `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_TEST_RESOURCE_GROUP` | Approved directory, subscription and dedicated test group |
| `TERRAFORM_STATE_RESOURCE_GROUP_NAME`, `TERRAFORM_STATE_STORAGE_ACCOUNT_NAME`, `TERRAFORM_STATE_CONTAINER_NAME` | Existing private backend coordinates |
| `ROUTE66_AZURE_IDENTITIES` | Audited JSON inventory of three roles, each containing `name`, `client` and `principal`. Obtain it from the [identity audit](../bootstrap/README.md). |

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

Retain the current CI group name including its region suffix. The workload region applies to all three temporary resources independently of group metadata.

1. Disable new admissions. Verify the previous deployment's cleanup and artifact removal. Keep recovery enabled for any open record.
2. Review regional ACI capacity, CPU and memory quota, Linux x64 image access, SQL licence acceptance and cost through shutdown. Include transfers and native services. Timeouts cannot cap charges if teardown fails.
3. Set the repository Actions variable `ROUTE66_AZURE_LOCATION`. Verify recovery before enabling another approved run. Live admission rejects missing or malformed values. Offline tests need no region.

Cleanup, including scheduled recovery, uses the original record's region and trusted Terraform revision even if the variable changes or disappears. The backend prefix, original scope fingerprint and identity reuse deadlines remain in force across changes. Do not edit old records to switch regions.

## Local usage

From the repository root, use Terraform 1.16.6 with the committed locks, Python 3.11 or newer and age 1.4.0. The following checks use mock providers and no backend. Provider installation may need network access.

```sh
set -e
root=deploy/azure/terraform
terraform -chdir="$root" fmt -check -recursive
terraform -chdir="$root" init -backend=false -input=false -lockfile=readonly
terraform -chdir="$root" validate -no-color
terraform -chdir="$root" test -no-color
python3 -B -m unittest discover -s .github/scripts -p 'test_*.py'
```

For local library tests, [run both container jobs](../../../build/local-certification.md#reproduce-a-job). This CI root accepts only recorded CI deployment IDs. Keep personal demos on separate resources and outside both CI state and identity scopes. It exports no demo credentials.

## First authorised trial

Use the reviewed `main` revision after the [merge checks](#pr-execution-and-the-merge-check) and its successful main push. Never use privileged credentials from a PR checkout. Keep publication disabled throughout the trial.

1. Dispatch [Azure CI preflight](../../../.github/workflows/azure-preflight.yml) on main. Require immutable claim verification, the synthetic encrypted exchange and confirmed artifact purge. This exercises the runners without signing in to Azure. Verify the release subject separately in a controlled nonpublishing check.
2. Confirm the [state and access drills](../state-access.md#prove-the-boundary-before-activation) and recovery contacts. Enable recovery first. Run [Terraform Azure destroy](../../../.github/workflows/terraform-azure-destroy.yml) on protected `main` with **Check recovery** selected and both text fields blank. Require the check job and manual result to pass with `Verified Azure operation check`. This verifies the same empty baseline as a scheduled sweep, including group inventory, state history and role assignments. An open record fails the check even after expiry. It cannot run Terraform, write records or delete resources. For a separately approved token diagnostic, select **Also check Entra exchanges** on that manual check. After verifying an empty baseline, the runner requests and discards each of the three grants without uploading them or calling the data services. Issued tokens remain valid until expiry. Leave this option off for normal recovery checks. A successful check does not establish schedule delivery. Keep the schedule enabled and monitor it independently. Run [manual readiness](../readiness.md#check-repository-settings) after activation.
3. Dispatch [Integration tests](../../../.github/workflows/integration-tests.yml) on main with both Azure and SQL Server selected. Require the complete execution below. Check the activity logs against the approved role definitions. Prove Service Bus administration works through the data plane and that delivery alone cannot administer entities. Confirm denial of neighbouring resources, state and unintended ACI operations.
4. Exercise interrupted apply, failed tests, cancellation, a stale handoff, lock contention, a lost runner and cleanup on a different VM. Confirm that an unexpired reuse guard blocks a new run and that an old token cannot reach a later deployment. Verify automatic and manual recovery, alert delivery, remaining resources and actual costs. Never create a real release tag as a trial.

## Live execution and evidence

The workflows serialize live tests and recovery across refs. Each attempt has one original ID, one tested revision and one release label. Inspect the [trusted lifecycle](../../../.github/workflows/azure-terraform.yml), [test jobs](../../../.github/workflows/integration-tests.yml) and final verdict together.

1. **Reserve and build.** Exchange ephemeral keys, reserve this attempt and build the candidate in an unprivileged SDK container without cloud credentials.
2. **Provision.** Validate and apply the saved plan. Verify Service Bus and storage. Persist the reuse guard, stage the bundle on the setup runner and upload the encrypted grants.
3. **Test native services in parallel with ACI.** The isolated runner starts Service Bus and Tables tests as soon as it receives the envelope. The setup runner rechecks the attempt, state, guard and bundle digest before starting ACI. Before starting ACI, the setup runner tests a conditional upload on the exact evidence blob and deletes only the matching probe version. It requests create permission first. Only a 403 with `AuthorizationPermissionMismatch` permits a second probe using write on that one blob. The launcher still requires first creation. A leaked write URL could overwrite the report until expiry. No container-wide access is delegated.
4. **Check both results.** ACI probes the four services over loopback. The controller reports fixed exit codes for startup, test project, packaging and upload errors before removing the group. It validates the bound evidence and [SQL inventory](../../../.github/scripts/container_sql.py). Inspect the ACI step and the isolated runner independently. Never print signed URLs, raw exceptions or container logs. An ACI failure after handoff still requires the reuse guard.
5. **Destroy and verify.** Wait for both jobs before deleting shared resources. Attempt cleanup on success, failure and cancellation, including partial provisioning. Require an empty test group and empty managed state, unchanged role baseline, intact token guards, matching completion record and confirmed removal of the setup, recipient and envelope artifacts. Delete ephemeral private keys on their own VMs. After each artifact deletion, allow up to 15 seconds of backoff for the run listing to reflect removal. A replacement ID or unconfirmed absence fails the gate. A failed test still blocks release after successful cleanup.

| Test stage | Required evidence |
|---|---|
| Management | The isolated Service Bus administration test passes with its dedicated identity. |
| ACI | All remaining assemblies and non-Table saga cases including SQL Server, PostgreSQL, MongoDB and RabbitMQ. Require fresh TRX matching SHA, attempt and digest. |
| Native | Real Service Bus and Tables tests with no skips. Offline Azure SQL compatibility coverage does not certify managed Azure SQL. |

Allow seven minutes each for setup and recipient artifacts, up to 25 minutes for the response and at most ten minutes of response validity. Infrastructure jobs have 30 minutes each and tests have 60 minutes. Every grant must remain valid through its use. Deployment expiry is two hours from reservation. These limits can fail an attempt before the job timeout.

**Token handoff.** The setup job verifies the GitHub assertion and checks the three scoped assignments before and after issuance. It requests each audited client and audience directly from the tenant over HTTPS. Follow [Microsoft's access token guidance](https://learn.microsoft.com/en-us/entra/identity-platform/access-tokens) and treat the returned token as opaque. Bound its usable lifetime with `expires_in` from request start. The encrypted envelope binds the role, requested audience, tenant, client, principal, expiry and token together. The checksum detects accidental swaps. Only Service Bus and Storage authenticate their access tokens. Never log token values, claims or response bodies.

**Immediate manual retry.** Start a new **Integration tests → Run workflow** on protected main. Do not use **Re-run jobs**. Only a fresh manual run may overlap prior manual token lifetimes. The [admission check](../../../.github/scripts/azure_deployment.py) verifies the clean history, empty state and workload group, matching completed workflow, successful purge job and empty artifact listing for each outstanding manual grant. An incomplete check blocks provisioning. Each attempt gets new names. A copied token could still reach the next manual workload because permissions cover the group. Keep test data disposable. Never use this exception for a tag, after a release with unexpired grants or on an unprotected branch.

**Release identity reuse deadline.** The [deployment controller](../../../.github/scripts/azure_deployment.py) reserves ten minutes of issuance, a maximum 24-hour managed identity token lifetime and five minutes of clock margin before issuing tokens. That gives a 24-hour 15-minute guard. It does not extend the two-hour deployment expiry or the ten-minute handoff. Previously verified clean records keep their original deadlines. Teardown proceeds immediately. The current release can proceed after verified success. A release, rerun or other ineligible deployment is refused until the latest recorded deadline, even when the test group is empty. A verified deferral delivers an encrypted refusal with no credentials so the receiver can exit promptly. No resource cleanup is needed for that exact unreserved attempt. Incomplete or conflicting evidence still requires recovery. Purge covers all handoffs from this run, including earlier attempts. Respect the reported UTC time and restart the full workflow only after it passes. Never delete guard records or weaken expiry checks.

### PR execution and the merge check

Require the following two strict checks on the latest proposed merge into `main`. Review their workflow definitions and actual jobs independently, particularly when a PR changes the checks themselves. Resolve outstanding findings before merging. Require independent approval of the final head except for the [temporary solo rehearsal](../readiness.md#temporary-solo-rehearsal). A revision merged under that exception is for manual testing only. Never tag it for a prerelease or stable release, even after restoring the normal review rules.

1. [Component tests](../../../.github/workflows/component-tests.yml) must report **PR and main checks**. Human-authored, human-triggered changes in the same repository run `test`. Forks, bots and uncertain origins run `fork-components` in isolation. Only the unselected component path should skip. Require both `Containers (full)` and `Containers (azure-sql)` with verified results and cleanup.
2. [Terraform validation](../../../.github/workflows/terraform-azure-plan.yml) must report **validate**. It checks the disposable workload root using mocked providers without backend access. This workflow is PR-only.

Immediately before merge, run the [evidence check](../../../.github/scripts/release_gate.py) from a clean, trusted checkout of the current `main` using a read-authorised GitHub CLI session. Set `PR_NUMBER` to the open PR number. If the PR introduces this check and the base lacks `--pr`, independently review and pin the checker and its imported release helper first. Keep those reviewed files in an isolated directory outside the PR checkout. Invoke that copy by absolute path from the clean base checkout so the Git revision check still uses the real base. Never pass operator credentials to an unreviewed PR script.

```sh
export GITHUB_REPOSITORY=late4dtrain/route66
export GITHUB_REPOSITORY_ID="$(gh api repos/late4dtrain/route66 --jq '.id')"
python3 -B .github/scripts/release_gate.py --pr "$PR_NUMBER"
```

Use branch rules where supported and enforce the same review manually where unavailable. Keep live access disabled until [enforceable protections](../readiness.md) are in place. The command checks evidence and does not merge. Block merge on missing, skipped, failed, stale or ambiguous required evidence. Guard the merge against head changes and repeat verification if the base moves. After merge, require a fresh `PR and main checks` result for the push to `main` with `test` and both container suites. A manual rerun on a different commit cannot supply that evidence.

### Prerelease and stable release tags

Both `v1.0.0-pre.1` and `v1.0.0` illustrate tags that can incur charges and publish publicly. After one-time activation, creation of a new protected tag requests release of the exact reviewed merge commit on `main`. Never move or reuse a tag. The [release app](../federation.md) trusts the restricted `azure-release` environment. The pipeline checks the exact tag and revision on every attempt.

The [release workflow](../../../.github/workflows/release.yml) validates the version and PR and main evidence, then requires a fresh live suite and cleanup. Neither a manual trial nor an earlier tag can supply this result. Only a positive verdict permits packaging. Verify the complete package set at the shared version, recheck the original tag and evidence and require matching package bytes before [NuGet sign-in](../../../README.md#release-workflow). There is no per-run approval or manual publication override.

For a retry, verify cleanup, the identity reuse deadline and exact remote tag first. Reconcile any packages already published. Use **Re-run all jobs** so the attempt gets a fresh deployment and package artifact. A cleanup-only retry cannot publish using earlier live results.

### Local rehearsal

After accepting the SQL Server Linux licence run `python -B .github/scripts/aci_local.py --accept-sql-server-eula` with Docker. This exercises the same bundle, four services, shared loopback and evidence checks. RBAC, transfer capabilities, ACI startup and Azure teardown require a separately authorised rehearsal.

## Migration and interrupted runs

Disable admission. Drain managed SQL deployments under the previous controller before switching. Only clean history with matching ownership, empty state and intact expiry evidence is accepted. Preserve the state prefix. Review [identity migration](../bootstrap/README.md#identity-group-migration) and [new permissions](../access/README.md) before activation.


1. Turn off `ROUTE66_AZURE_ENABLED` and suspend new release tags. Keep `ROUTE66_AZURE_RECOVERY_ENABLED`, main recovery permissions, original settings and monitoring available. Treat unresolved resources as billable. Before changing identity, naming or backend schemes, drain previous deployments with their original trusted code and state. Never adopt unrelated or legacy state.
2. Locate `ci-<run-id>-<original-attempt>` in the provisioning summary or active record. Verify repository, original run, revisions, release label, region, backend fingerprint, expected IDs, ownership tags, lineage and lease. Confirm all writers have stopped. Never force-unlock. Preserve the original key and guard history. Missing state alone cannot prove cleanup.
3. After the original workflow completes, dispatch [Terraform Azure destroy](../../../.github/workflows/terraform-azure-destroy.yml) on `main`. Explicitly select **Destroy deployment**, supply that original `deployment_id` and set `confirmation` to `DESTROY`. API and CLI callers must also supply `operation=Destroy deployment`. Scheduled recovery runs at minutes 17 and 47 UTC each hour and checks overdue deployments after two hours. Schedules may be delayed or disabled after inactivity. Verify the schedule before a release window. Escalate a failed sweep or unrecorded resource immediately.
4. Remove an owned ACI group first. Import only exact missing Terraform targets from an attempted apply. Foreign tags, resources or ambiguous inventory must block deletion. Never sweep by prefix or discard failed state.
5. Verify zero managed resources in state, an empty test group, matching clean records, retained guards, unchanged standing identity baseline and unaffected neighbouring resources. Confirm handoff purge separately on the original run. A successful infrastructure recovery alone cannot prove artifact cleanup. Reconcile missing records, outstanding leases, late operations and failed artifact deletion before resuming.
6. Keep the three existing groups, reusable identities and both state prefixes. For long idle periods, suspend periodic checks only after verifying no resources or outstanding runs. For retirement, wait for issued tokens to expire and withdraw [identity grants](../bootstrap/README.md#reuse-and-recovery) and [provisioning access](../access/README.md#revocation) separately after reconciliation.
