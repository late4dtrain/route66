# Local production certification

Use [certify_local.py](certify_local.py) to validate a specific Route66 candidate against disposable services. The [Phase 9 plan](../plan/production-readiness-09-production-certification.md) separates local evidence from live Azure certification. No part of this runner provisions Azure resources, dispatches a workflow, publishes packages or creates a release tag.

## Before running

1. Use a local checkout with Git history including `81195e6` and `28dc50c`, Python 3.11 or later, the .NET 10 SDK and Docker with Linux containers. Run from the repository root. Keep the source and harness fixed until the run finishes. The runner rejects pending product, deployment and workflow changes. It records the Git revision and a separate digest for the local tooling, including new files.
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
python -B build/certify_local.py --accept-sql-server-eula
```

For a capacity decision reserve a quiet, dedicated host for the complete comparison, three sequential two-hour soaks and recovery exercises. Record the CPU, memory, storage class and concurrent activity. Keep logging, process limits, broker settings, persistence and driver configuration fixed. Do not run an integration suite or another performance job alongside the timed tests.

```sh
python -B build/certify_local.py --accept-sql-server-eula --dedicated-host
```

The second command uses the original alert holds and the [extended performance profile](../perf/README.md). It requires three rotating rounds with an identical-binary control. Each target rate uses 3,000 measured 1 KiB events. Additional offered rates test sustained capacity. A noisy result, missing measurement or missed gate leaves the profile unapproved. The default run cannot substitute for these comparisons, heap windows or a five-minute drain test.

## What the runner verifies

| Stage | Evidence and stop condition |
|---|---|
| Build | Two forced restores bypass the HTTP cache. Both Release builds run without incremental compilation. A dependency graph mismatch stops the run. |
| Checks | Formatting, release boundaries, Python tests and both sanitised broker snapshot versions must pass. No live broker management credentials are needed for the snapshots. |
| Component tests | Run with integration tests excluded. Expect every solution test assembly and no failed or skipped results. |
| Local packages | The [smoke tests](smoke_packages.py) build a fresh local feed, validate dependencies, package contents and MIT metadata and compile clean consumers. The [online audit](dependency-audit.md) must cover the restored solution and those consumers. |
| Full tests | Run the unfiltered Release suite against the local services. The [TRX verifier](verify_azure_test_results.py) checks each required provider variation and incident scenario, including restricted and unrestricted replies, conflicting repairs, authorisation cases, broker routing and malformed receipts. It rejects stale runs or individual execution timestamps, missing or duplicate assemblies, unknown test executions, aborted runs, failures and skips. Every component test ID must appear at least as often in the full run for its assembly. The runner rechecks artifact hashes before comparing the two sets. |
| Recovery | [Two compatible application builds](CertificationDrill/README.md) use the packed packages. The external ledger reconciles producer identities, durable receipts, two independent subscriber effects, attempts and final disposition with broker and database observations. The backup drill uses a quiescent PostgreSQL copy. |
| Monitoring | [Prometheus and Grafana](LocalMonitor/README.md) scrape actual Route66 observations from a controlled SDK processor. Confirm failed and recovered readiness, firing and resolved notifications and the dashboard queries. |
| Performance | [The load driver](../perf/README.md) builds against both historical sources and the candidate. Verify delivery, overload, restart, slow storage, broker interruption and cleanup. Keep the measured scope separate from hypothetical production rates. |

For an independent results check, use the full stage's UTC `started` timestamp from the report. Use a new destination if writing another evidence file. The timestamp must include its offset.

```sh
python -B build/verify_azure_test_results.py artifacts/phase9a/RUN/full --integration --sql-server --local-since START_UTC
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
