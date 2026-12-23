# Local production certification

Use [certify_local.py](../.github/scripts/certify_local.py) to validate a specific Route66 candidate against disposable services. The [Phase 9 plan](../plan/production-readiness-09-production-certification.md) separates local evidence from live Azure certification. No part of this runner provisions Azure resources, dispatches a workflow, publishes packages or creates a release tag.

## Container checks on pull requests

The [Component tests workflow](../.github/workflows/component-tests.yml) checks the PR merge revision when a PR opens, reopens, changes or becomes ready for review. The fast job and both Docker jobs must pass. They run independently, including on drafts and fork PRs when GitHub permits execution. A pending approval or merge conflict can prevent a run. Every push to `main` repeats both container jobs and the fast job on the pushed revision. **PR and main checks** requires the correct fast job for the event, two successful matrix results and cleanup. Manual dispatch of Component tests retains the fast job only. There is no cloud login, infrastructure deployment, package publication or dependency on a private simulator repository.

### Fork and bot isolation

PRs can use the proposed merge's host launcher and the standard fast job only when the head repository ID is present and matches the base repository ID, and GitHub identifies both the PR author and the event sender as `User`. A bot updating a human-authored PR still triggers isolation.

For every other PR, the fast job and both integration jobs check out the exact base revision as `control` and the proposed merge as `candidate`. Only the base's orchestration and verification scripts run on the host. [Fast checks](fork_components.sh) receive a Git archive through standard input. The [dependency audit](dependency-audit.md#online-release-readiness-check) must pass. Its JSON report stays in the disposable container and is discarded on removal. These jobs upload no artifacts.

Integration jobs snapshot only solution inputs from the candidate. The SDK runs as a non-root user with no Linux capabilities, Docker socket, daemon setting or runner control files. The test container stops before the host checks the file types and sizes of the reports and verifies their contents. Candidate code must never supply a missing control script. New harness behaviour on a fork takes effect after review and merge to the base.

This assumes human contributors with write access to this repository are trusted to change workflow code. Same-repository branches from those contributors can exercise changes to the launcher. For external contributors, require [review of fork runs](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/approve-runs-from-forks) in the repository settings, especially changes to workflow YAML. A PR can propose edits to its own workflow. Never approve a change that bypasses the isolation checks. Use disposable hosted runners. Do not grant the workflow secrets or access to a self-hosted runner.

### Reproduce a job

Use Python 3.11 or later, Git and Docker with Linux x64 containers. On Linux, run the launcher as a non-root user with access to the local Docker daemon. The SDK container uses the host user and group IDs and rejects UID 0. Allow outbound access to the public image registries, GitHub source archives and NuGet. From the repository root, choose both jobs or one job after accepting the applicable image terms. The combined command stops if a job or its cleanup fails.

| Job | Local command |
|---|---|
| Both jobs in sequence | `python -B .github/scripts/container_tests.py both --accept-sql-server-eula --accept-azure-sql-eula` |
| Full Release solution | `python -B .github/scripts/container_tests.py full --accept-sql-server-eula` |
| Azure SQL compatibility | `python -B .github/scripts/container_tests.py azure-sql --accept-azure-sql-eula` |

Review the [SQL Server container licence](https://go.microsoft.com/fwlink/?linkid=857698) and [Azure SQL Database preview container terms and prerequisites](https://learn.microsoft.com/en-us/azure/azure-sql/database/azure-sql-database-container-quickstart?view=azuresql) separately. Route66 CI has explicit approval for these two disposable test images. Its matrix passes the corresponding flag for each job. Review the terms before reusing this workflow elsewhere or changing images. No repository secrets, variables or live Azure switches are needed.

The [launcher](../.github/scripts/container_tests.py) checks the local Docker context and pulls missing images by digest. Each job builds in a disposable .NET SDK container and uses a private bridge with no published ports. The snapshot includes current, non-ignored solution files. The checkout, Git credentials and Docker socket are never mounted in the test container. Test results, network, temporary credentials, certificates and anonymous volumes are scoped to one run. Runner time, disk and image downloads still count towards CI usage.

- **Full** runs RabbitMQ 4.4, SQL Server 2022, PostgreSQL 17, a MongoDB 7 replica set and Azurite Tables with [AlmostServiceBus](https://github.com/gkinsman/AlmostServiceBus/tree/39523d394222a694d8d1c9314bb72e50c7b650fd). The [simulator helper](../.github/scripts/container_bus.py) verifies a pinned MIT source archive and builds it inside the SDK image. It uses the simulator’s typed XML writer for correlation filter properties because the original response omitted the type required by the Azure SDK. Remove that local build adjustment once the upstream version passes both subscription rule tests unchanged. The simulator uses HTTPS administration on `bus:443` with a job-local CA and development AMQP without TLS on `bus:5672`. RabbitMQ listens separately on `rabbit:5672`. Both addresses stay on the private bridge. The [verifier](../.github/scripts/verify_azure_test_results.py) requires fresh Release results and all provider checks, including Service Bus. Keep `--azurite` out of this check because it would exclude Service Bus.
- **Azure SQL** creates a new database and checks the connected database, engine edition 5 and SQL Azure edition. The local preview image supplies SQL compatibility evidence only.

Both jobs check their own fresh results against the [SQL inventory](../.github/scripts/container_sql.py). Each SQL method must run with the expected provider, fixture and individual xUnit theory variants. The full job additionally calls `container_sql.verify(results, since, full=True)` and requires the PostgreSQL and MongoDB rows of shared theories to pass too. The Azure SQL job calls `container_sql.verify(results, since)` and allows skips only for those explicitly enumerated, unconfigured provider rows.

Use the last reported stage to distinguish a pull, build, service, test or results failure. Reproduce with the same command and revision. Keep raw Docker output, settings and TRX files private. Check available memory, Docker disk, network access and outstanding containers labelled `route66.certification` after a hard interruption. Inspect ownership before removing anything. When updating images, review the digests in the launcher, the simulator source revision and archive hash, service probes and expected test inventory together. Re-run both jobs and the Python regression tests.

## Before running

The following instructions apply to the separate performance and recovery runner. It still uses an existing TLS simulator on the host.

1. Use a local checkout with Git history including `931bbdd` and `b9d36db`, Python 3.11 or later, the .NET 10 SDK and Docker with Linux containers. Run from the repository root. Keep the source and harness fixed until the run finishes. The runner rejects pending product, deployment and workflow changes. It records the Git revision and a separate digest for the local tooling, including new files.
2. Use a local Docker socket. Reserve space for temporary builds, service data, private packages and raw test output. Confirm Docker can run the five services below alongside the monitoring stack. Check the [SQL Server Linux container licence](https://go.microsoft.com/fwlink/?linkid=857698) before supplying the acceptance flag. SQL Server data is disposable.
3. Start a dedicated [Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md#test-against-a-local-simulator) on this machine. Trust its local development certificate. Provide its namespace-level client profile through `ROUTE66_SERVICEBUS_CONNECTION_STRING` in the invoking process, using only the localhost endpoint, key name and key. Protect this value as a secret. The simulator must support administration, session processors, filters, expired locks and native dead-letter subqueues. The runner verifies loopback resolution and trusted TLS on both 443 and 5671. It leaves the simulator running. Never point it at a shared production namespace.
4. Allow access to the normal NuGet restore sources and public advisory data. Preload the five service images below. The monitoring step can pull its listed images if missing. The run uses private disposable application identities. It drops inherited provider settings and cloud tokens. Other service endpoints are generated internally and bind to random ports on `127.0.0.1`.
5. Record the release owner, operator, supported combinations, retention horizon, recovery objective and acceptable data loss before sign-off. The validation profile tests zero lost or duplicate **protected effects**. It cannot assign business objectives or approve a release.

| Dependency | Local image | Check |
|---|---|---|
| RabbitMQ | `rabbitmq:4.4-alpine` | AMQP handshake before broker diagnostics, publish confirmations, receipt effects and settlement |
| SQL Server | `mcr.microsoft.com/mssql/server:2022-latest` | SQL query and fresh test database |
| PostgreSQL | `postgres:17` | Ready TCP listener, transactional receipts and isolated database snapshots |
| MongoDB | `mongo:7` | Single-node replica set elected writable primary |
| Azurite | `mcr.microsoft.com/azure-storage/azurite:3.37.0` | Table service and an ephemeral account for saga tests |
| Monitoring | `mcr.microsoft.com/dotnet/aspnet:10.0`, `prom/prometheus:v3.5.0`, `grafana/grafana:12.3.2` | Local network namespace with only loopback available |

Use `docker pull` with each missing image name. Image IDs are recorded in the evidence. Keep those IDs fixed when comparing runs. Direct uses no broker. Tables support applies to saga state only.

## Choose the profile

Run the end-to-end validation first. This includes all component and integration tests, all seven paired application cases, accelerated monitoring and short performance exercises.

```sh
python -B .github/scripts/certify_local.py --accept-sql-server-eula
```

For a capacity decision reserve a quiet, dedicated host for the complete comparison, three sequential two-hour soaks and recovery exercises. Record the CPU, memory, storage class and concurrent activity. Keep logging, process limits, broker settings, persistence and driver configuration fixed. Do not run an integration suite or another performance job alongside the timed tests.

```sh
python -B .github/scripts/certify_local.py --accept-sql-server-eula --dedicated-host
```

The second command uses the original alert holds and the [extended performance profile](../perf/README.md). It requires three rotating rounds with an identical-binary control. Each target rate uses 3,000 measured 1 KiB events. Additional offered rates test sustained capacity. A noisy result, missing measurement or missed gate leaves the profile unapproved. The default run cannot substitute for these comparisons, heap windows or a five-minute drain test.

## What the runner verifies

| Stage | Evidence and stop condition |
|---|---|
| Build | Two forced restores bypass the HTTP cache. Both Release builds run without incremental compilation. A dependency graph mismatch stops the run. |
| Checks | Formatting, release boundaries, Python tests and both sanitised broker snapshot versions must pass. No live broker management credentials are needed for the snapshots. |
| Component tests | Run with integration tests excluded. Expect every solution test assembly and no failed or skipped results. |
| Local packages | The [smoke tests](../.github/scripts/smoke_packages.py) build a fresh local feed, validate dependencies, package contents and MIT metadata and compile clean consumers. The [online audit](dependency-audit.md) must cover the restored solution and those consumers. |
| Full tests | Run the unfiltered Release suite against the local services. The [TRX verifier](../.github/scripts/verify_azure_test_results.py) checks each required provider variation and incident scenario, including restricted and unrestricted replies, conflicting repairs, authorisation cases, broker routing and malformed receipts. It rejects stale runs or individual execution timestamps, missing or duplicate assemblies, unknown test executions, aborted runs, failures and skips. Every component test ID must appear at least as often in the full run for its assembly. The runner rechecks artifact hashes before comparing the two sets. |
| Recovery | [Two compatible application builds](CertificationDrill/README.md) use the packed packages. The external ledger reconciles producer identities, durable receipts, two independent subscriber effects, attempts and final disposition with broker and database observations. The backup drill uses a quiescent PostgreSQL copy. |
| Monitoring | [Prometheus and Grafana](LocalMonitor/README.md) scrape actual Route66 observations from a controlled SDK processor. Confirm failed and recovered readiness, firing and resolved notifications and the dashboard queries. |
| Performance | [The load driver](../perf/README.md) builds against both historical sources and the candidate. Verify delivery, overload, restart, slow storage, broker interruption and cleanup. Keep the measured scope separate from hypothetical production rates. |

For an independent results check, use the full stage's UTC `started` timestamp from the report. Use a new destination if writing another evidence file. The timestamp must include its offset.

```sh
python -B .github/scripts/verify_azure_test_results.py artifacts/phase9a/RUN/full --integration --sql-server --local-since START_UTC
```

The ordinary verifier and infrastructure-free component workflow remain available. A partial test run cannot supply certification evidence. The local runner has no switch for a remote test service.

## Evidence, failure handling and cleanup

Each invocation creates a new private `artifacts/phase9a/<run>/` directory. The runner never combines evidence from separate runs. These files remain outside source control.

- `report.json` contains the revision, tooling digest, SDK, host, Docker limits, input graphs, stage timings, assembly results, package versions and cleanup outcome. A completed stage cannot promote an incomplete run.
- `components/`, `full/` and `coverage.json` hold private test evidence. The coverage file records execution counts per required check and per-assembly hashes.
- `packages/` holds the exact local packages. Reuse this archive and verify each recorded SHA-256 before a follow-up exercise on the same candidate. A local repack can embed a different temporary symbols path in its binaries even when the source revision and package versions match. Keep the [audit report](dependency-audit.md) with the candidate.
- `recovery/ledger.jsonl`, `monitoring/result.json` and `performance/performance.json` distinguish observed effects, alert times, process evidence and capacity decisions. An observed monitoring timeout or timing miss preserves the available measurements in `monitoring/timing-failure.json`. `hashes.json` indexes all prior evidence by SHA-256. Retain its printed digest separately.
- Keep raw TRX, generated manifests, binaries and diagnostics private. Share only redacted totals, thresholds, version identities and hashes. Do not publish credentials, payloads, local paths or test host details.

A zero exit from the validation profile confirms functional checks and reconciliation. Review `steps.performance.tunedP99MissesMs` separately. A missed target keeps that configuration unapproved. Only the extended profile can pass the capacity checks, and only after all stages, cleanup and final source verification succeed.

A nonzero exit requires investigation. Preserve the failed evidence. Stop on a missing effect, duplicate protected effect, incorrect scope, unexplained settlement or exposed secret. Inspect the responsible stage before restarting with a fresh run ID. Never purge an ambiguous receipt to force a pass.

The runner removes its own disposable containers on completion, exceptions and normal interruption. If Docker or the host itself stops, inspect containers carrying the exact `route66.certification=<run>` label. Monitoring uses a distinct `route66.monitor` label. Verify ownership and reconcile the saved evidence before removing any orphan. Leave existing developer services and the simulator untouched.

The release owner must record a decision per tested combination. Any unresolved correctness or security failure blocks the affected scope. Unverified tuning stays disabled. [Phase 9B](../plan/production-readiness-09-production-certification.md#pr-9b-real-azure-certification) needs its own authorisation, branch, PR and evidence.
