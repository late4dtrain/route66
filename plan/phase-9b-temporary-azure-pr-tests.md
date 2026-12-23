# Phase 9B · Containers on PRs and main, live Azure for releases

**Container CI and live certification scope**

[Phase 9 certification criteria](production-readiness-09-production-certification.md#pr-9b-real-azure-certification) · [Current local harness](../build/local-certification.md) · [Current Azure runbook](../deploy/azure/terraform/README.md)

**Runner and release decision** — The [ACI implementation plan](phase-9b-standard-github-runners.md) supersedes the managed Azure SQL design for live runs. GitHub Free standard runners coordinate the tests. AKS and paid pools remain deferred.

## Objective and delivery order

Run repeatable, disposable container tests on every PR and every push to `main` without Azure access. Allow a manual live rehearsal from `main`. Require fresh tests against temporary Azure Service Bus and Table Storage using managed identities, alongside the four ACI services on every prerelease and stable release. Verify identity isolation and cleanup before packaging or publication.

| Order | Deliverable | Merge condition |
|---|---|---|
| **PR 1 · Container tests** | Add an unprivileged integration check to [Component tests](../.github/workflows/component-tests.yml). Include the local emulators and database images. | A fresh PR runner can execute and verify the entire container matrix without Azure access. Demonstrate failure detection and cleanup. |
| **Live Azure revision** | Implement the [ACI checklist](phase-9b-standard-github-runners.md#3-implement-the-aci-test-group) including access review, test coverage, release gates and recovery. | Pass PR 1 and all offline infrastructure, security and package checks. Run both container suites again on `main`. Require the live trial and teardown before publishing every prerelease and stable release. |

Keep PR 1 free of changes to Azure resources, live jobs, identity grants, state, product authentication and release automation. No deployment, paid trial, grant, publication or repository visibility change is authorised by this plan. Long soaks, production canaries and operational sign-off remain in the parent plan.

## Current coverage and target matrix

[Component tests](../.github/workflows/component-tests.yml) now includes two container jobs on PRs and pushes to `main`. The manual offline [integration workflow](../.github/workflows/integration-tests.yml) still supports a reduced profile. The revised live path requires the full suite with SQL Server in ACI. [Terraform](../deploy/azure/terraform/main.tf) owns the disposable services inside a pre-existing group. Keep that group empty between runs. The GitHub preflight uses synthetic data and supplies no evidence of live Azure access.

| Coverage | PRs and pushes to main | Authorised manual run or release tag |
|---|---|---|
| RabbitMQ, PostgreSQL, MongoDB | RabbitMQ 4.4, PostgreSQL 17, MongoDB 7 with a writable replica set | Fresh containers in one ACI group |
| SQL Server | SQL Server 2022 container | SQL Server 2022 in the same ACI group |
| Azure SQL Database | Separate [Azure SQL Database container](https://learn.microsoft.com/en-us/azure/azure-sql/database/azure-sql-database-container-quickstart?view=azuresql) compatibility run | Offline compatibility evidence only. No managed database provisioned |
| Service Bus | Compatible local simulator with administration and AMQP | Temporary Standard namespace |
| Table Storage | [Azurite Table service](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite) | Temporary Standard LRS StorageV2 account |
| Direct, in-memory and SQLite | Existing Release suite and disposable local files | Same coverage |

Keep SQL Server and Azure SQL results distinct. The Azure SQL image and Azurite Tables are preview test targets. Only a live run can establish cloud authentication, endpoint and service behaviour. Local credentials are generated for disposable services and never authorise Azure access.

## PR 1 · Container tests on every PR

### 1. Trigger and isolate the job

- [ ] Add required integration jobs to the existing `Component tests` workflow on `pull_request` events `opened`, `reopened`, `synchronize` and `ready_for_review`. Cover all paths, draft, fork and bot PRs subject to GitHub's [event and approval rules](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#pull_request). Test the event's merge SHA. Treat a conflict, pending approval or missing run as unverified.
- [ ] Preserve the workflow name, path, fast component job, package smoke checks and dependency audit. Run the container checks independently of the fast job. Require the fast job, full container suite and separate Azure SQL compatibility job for a successful PR result. Run both suites on every push to `main` as well. Keep manual component checks available.
- [ ] Use fresh hosted Linux runners with `contents: read`, no persisted checkout credentials, secrets, OIDC, cloud login, remote state, write permissions or publishing. Keep superseded-run cancellation local to this workflow. Never use `pull_request_target` to run candidate code or relax the trusted event checks in `integration-tests.yml`.
- [ ] Use the proposed merge's launcher and standard fast job only when the head repository ID is non-empty and matches the base repository ID and both the PR author and the event sender are human GitHub users. Test bot updates to human-authored PRs and missing repository IDs.
- [ ] Apply [fork and bot isolation](https://github.com/late4dtrain/route66/pull/62#discussion_r5021814926) to every other PR. Check out the event's exact base SHA as `control` and the merge SHA as `candidate` in separate directories. Only the base's launcher, helpers and verifier may run on the Docker host. A missing base harness must fail closed. Stream the candidate's fast checks, including Python tooling and package builds, into a separate disposable non-root container. Require the [dependency audit](../build/dependency-audit.md#online-release-readiness-check) to pass and discard its report with the container. Upload no artifacts from these jobs. Never import or execute candidate scripts on the host.
- [ ] Give the integration SDK container only a read-only source archive, fresh private results directory and job-local test settings. Drop Linux capabilities and prevent privilege escalation. Deny access to the Docker socket, daemon TCP endpoint, runner commands, checkout credentials and shared caches. Stop the container and check file type, size and XML before parsing results. Verify socket absence and failure on substituted inputs. Require independent [review of fork workflow changes](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/approve-runs-from-forks) before approving a run. The YAML itself can be proposed by a PR.
- [ ] Measure disk, memory, parallel jobs and duration on the target runners. Separate the Azure SQL compatibility job from the full suite so the two SQL engines do not compete for port 1433 or memory. Bound startup, test and cleanup times. Include runner minutes in the cost estimate.

### 2. Start disposable services on a clean runner

- [ ] Reuse [local_services.py](../.github/scripts/local_services.py) for service startup, clean environment, probes and disposal. Extract a focused integration entry point. Leave the long certification, monitoring and performance exercises out of routine PRs. Pin actions by commit and images by reviewed digest, pull missing images explicitly and record versions.
- [ ] Confirm CI usage rights and licence acceptance separately for SQL Server, the Azure SQL preview image and the chosen simulator. Prior acceptance for a local SQL Server run does not establish CI acceptance. Treat a missing approval or unavailable image as an open dependency. Never report a partial run as complete.
- [ ] Generate job-local credentials, certificates, names and isolated storage. Use a private Docker bridge with no published host ports. Avoid inherited provider settings, mask secrets and use unique container labels. Probe actual operations with bounded retries. Check RabbitMQ publish/consume, PostgreSQL readiness, a MongoDB transaction after primary election, a query in each new SQL database and an Azurite table write/read.
- [ ] Automate startup of the [PR Service Bus simulator](../.github/scripts/container_bus.py). Verify HTTPS administration on `bus:443` with the job-local CA and restrict development AMQP without TLS to `bus:5672` on the private bridge. Use `rabbit:5672` for RabbitMQ. Reject external namespaces. Prove dynamic entity creation and deletion, filters, sessions, lock expiry and redelivery, and queue and subscription dead letters. Keep the [separate host certification runner](../build/local-certification.md#before-running) on loopback TLS ports 443 and 5671.
- [ ] Clean up labelled containers, networks, volumes, test certificates, local databases and temporary files on success and failure. Verify cancellation and runner disposal. Keep cleanup scoped to this run.

### 3. Prove execution and gate the result

- [ ] Run [two independent SQL inventories](https://github.com/late4dtrain/route66/pull/62#discussion_r5021815000) on different workers with the same merge SHA. Each command below is its own matrix entry. It creates a separate temporary directory, service network and database. Pass only the approved licence flag for that entry. Both jobs must exit successfully after teardown.

```sh
python3 -B control/.github/scripts/container_tests.py full --accept-sql-server-eula --candidate candidate
python3 -B control/.github/scripts/container_tests.py azure-sql --accept-azure-sql-eula --candidate candidate
```

- [ ] **Full** — Connect the SQL Server fixtures to the SQL Server 2022 container, verify engine edition 3 and enable all other local services. Record UTC start immediately before unfiltered `dotnet test src/Route66.slnx --configuration Release --no-build --logger trx --results-directory /results`. Run [the full verifier](../.github/scripts/verify_azure_test_results.py) with that job's results and `--integration --sql-server --local-since <full-start>`. Omit `--azurite` because it suppresses Service Bus checks. Also run `container_sql.verify(full_results, full_start, full=True)` to require every SQL method, fixture and theory variant, including PostgreSQL and MongoDB rows in shared theories. Require every assembly and zero skips.
- [ ] **Azure SQL** — Generate only the SQL fixture setting against the preview image. Reject the wrong database, engine edition other than 5 or edition other than SQL Azure. Start a new UTC window and run the Release command in this job with `--filter` set to [container_sql.FILTER](../.github/scripts/container_sql.py). Invoke `container_sql.verify(sql_results, sql_start)` on this job's own directory. Require every SQL method, provider, fixture and theory variant across all six relevant assemblies. Only explicitly enumerated PostgreSQL and MongoDB rows may skip. Never reuse a results directory or substitute a pass from the other job. Record target, image digest, revision and sanitised totals.
- [ ] Reject empty, partial, duplicate, stale, failed, unexpectedly skipped or wrong-engine results. Add regression tests for a missing simulator, unavailable replica set, SQL Server substituted for Azure SQL, a failed probe, timeout, cancellation and cleanup failure. Publish only sanitised counts, timings, check links and revision. Keep raw exceptions, connection settings and message bodies out of logs.
- [ ] Update the [test instructions](../README.md#running-the-tests) and [local harness guide](../build/local-certification.md#reproduce-a-job). Document one-command local reproduction, non-root Docker access on Linux, image updates, failure diagnosis and how the manual offline workflow differs. Verify normal, draft, fork and refreshed revisions where GitHub allows them. Check that passing components cannot hide missing integration evidence. Require the checks in repository rules where available and verify them during merge otherwise.

**PR 1 acceptance** — A new PR and each updated revision get the container checks with Azure disabled. All listed targets run on clean runners, the two SQL results are distinguishable, and breaking one required service turns the check red. No cloud access or manual simulator setup is needed.

## Live Azure revision

Follow the [standard runner and ACI plan](phase-9b-standard-github-runners.md) for the implementation order, identity isolation, budget, verification and rollback. Keep the two offline inventories above intact. Require both ACI provider results and real Azure service results for the same attempt, followed by verified teardown before publication. Any missing coverage blocks the release.
