# Phase 9 — Production certification

**9A implemented with local sign-off open · 9B live ACI revision planned · Real Azure work comes last**

[Previous · Security and operations](production-readiness-08-security-and-operations.md) · [Reliability hardening](production-readiness-07-reliability-hardening.md) · [Original capacity criteria](production-readiness-06-performance.md#acceptance-criteria)

## Objectives

Establish which combinations of Route66 packages, broker settings and durable stores can be operated at a measured load. Prove upgrade, rollback, recovery and operator procedures against the release candidate. Record separate decisions for local and cloud environments. Certification is scoped to the recorded versions, workload and limits.

## Delivery order and isolation

| Order | Change set | Entry condition | Exit evidence |
|---|---|---|---|
| 1 | **PR 9A · Local certification** | Phases 7 and 8 merged into `main` | Reproducible local suite, package and resilience checks, operating limits, open exceptions and signed-off scope for cloud testing |
| 2 | **9B PR 1 · Container integration** | 9A merged | Every PR runs the container matrix without cloud access. Each required service has fresh results and verified cleanup. |
| 3 | **9B PR 2 · Real Azure certification** | Container PR merged, local blockers resolved for the proposed Azure scope, new branch based on updated `main` | Reviewed managed identity, infrastructure and live-test changes, followed by authorised trial evidence and verified teardown |

Follow the [Phase 9B implementation plan](phase-9b-temporary-azure-pr-tests.md) and its [live ACI revision](phase-9b-standard-github-runners.md). Ordinary PR checks use local containers without Azure credentials. The manual [integration workflow](../.github/workflows/integration-tests.yml) defaults to Azure disabled. The [release workflow](../.github/workflows/release.yml) explicitly enables live tests and can publish packages. This plan authorises no provisioning, release tags or publication.

## Dependencies and technical decisions

- Use [Phase 7](production-readiness-07-reliability-hardening.md) regression cases and [Phase 8](production-readiness-08-security-and-operations.md) package, topology, readiness and operator checks. Keep production code changes out of certification evidence. If testing exposes a defect, fix it in its owning component, update the candidate SHA and rerun affected cases before claiming a pass.
- Freeze the source SHA, dependency graph, synthetic package versions, build configuration, test host and profile before each run. Validate the same package contents in both environments. If 9B changes a runtime package, rerun its local checks and invalidate superseded evidence.
- Choose one release owner and one operator for the drills. Agree the target rates, business latency limits, recovery time objective, maximum tolerable data loss, retention horizon and supported provider matrix before starting. Keep the existing Phase 6 targets visible alongside deployment-specific objectives.
- Use synthetic business data and disposable resources. Record counts, timings, configurations without secrets, artifact hashes and scoped run identifiers. Keep connection details, credentials, raw messages, Terraform state, sensitive plans, business identifiers and unrestricted logs out of the repository.

## PR 9A Local certification

**Local branch** · `feature/production-readiness-09-local-certification`

### A1. Make the local run repeatable

- [x] Add a certification guide and a local runner under `build/` or `perf/`. Separate service setup, restore, execution, result checks and cleanup. Use an isolated run ID, fresh TRX and ledger directories, explicit loopback endpoints and health checks. Refuse nonlocal service targets. Avoid ambient cloud credentials. Stop only the resources created by this run, including on failure.
- [x] Run the [Phase 7 common checks](production-readiness-07-reliability-hardening.md#common-local-checks), Phase 8 dependency audit and topology fixtures. Repeat a clean restore and Release build. Pack into a private local feed, run the existing consumer matrix, inspect actual versions and verify package contents and MIT metadata. Record every required test assembly and provider variation.
- [x] Include Direct, RabbitMQ, a [local Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md#test-against-a-local-simulator), SQL Server, PostgreSQL, a transaction-capable MongoDB replica set and Azurite. Use the supported provider combinations for each feature. Tables covers saga state only. Verify simulator TLS and management support, sessions, lock expiry and dead-letter subqueues. Disclose any unsupported cases.
- [x] Extend [TRX verification](../.github/scripts/verify_azure_test_results.py) and [its tests](../.github/scripts/tests/test_verify_azure_test_results.py) for new required scenarios. Fail a full run on a missing assembly, skipped required variation, stale results, failure or an unaccounted input. Keep the quick infrastructure-free CI lane intact.

Use the [local runner](../build/local-certification.md#choose-the-profile) for certification. To recheck just the unfiltered Release suite against the same isolated services, capture the UTC start and write to a fresh directory.

```sh
started=$(date -u +%FT%TZ)
results=artifacts/phase9a-local-$(date -u +%Y%m%dT%H%M%SZ)
mkdir -p artifacts && mkdir "$results" &&
dotnet test src/Route66.slnx --configuration Release --no-build --logger trx --results-directory "$results" &&
python -B .github/scripts/verify_azure_test_results.py "$results" --integration --sql-server --local-since "$started"
```

The verifier reads saved test results only. Strict local verification requires Service Bus. Only the full runner compares every component test ID and theory row count against the unfiltered results. A reduced run with `--azurite` cannot certify the local matrix. The merged Phase 6 reference passed 1,965 tests with 103 required checks. Reconcile the new test inventory instead of hard-coding those totals.

### A2. Exercise failures, upgrades and rollback

- [x] Build two isolated applications from the local feed with different subscriber identities, a shared source across replicas of each, a durable producer outbox and idempotent consumer effects. Separate the test ledger from the application transaction. Track producer, original message ID, endpoint, ordering key, expected effects and final disposition.
- [x] Run a control, then inject one failure at a time. Capture the failed operation, recovery owner, cursor or revision, attempt count, settlement, duplicate attempts, committed effects and elapsed recovery. Inject both graceful shutdown and abrupt process death. Reconcile against independent broker and store observations.
- [x] Exercise rolling contract and handler changes using two compatible builds on the same supported schema. Install readers before writers. Retain old aliases, converters and timer mappings until pending work drains. Test stale readers, rollback with pending sends and a new reader rejecting an already committed body. Pre-release schema upgrades remain out of scope.
- [x] Run the [incident exercise](../docs/operations.md#repair-one-failed-delivery). Verify an unauthorised request, preview, authorised conditional resume, lost response, restart and repeated operation ID. Confirm other subscribers stay independent. Rehearse recovery of a synthetic backup into an isolated store, reconciling duplicates and pending work before enabling consumers.
- [x] Scrape real local metrics, evaluate [alert rules](../docs/operations/alerts.yml), load the [dashboard](../docs/operations/dashboard.json) in a local monitoring stack and confirm the signal clears after recovery. Capture detection and resolution times. A parser-only check leaves runtime monitoring unverified.

| Fault | Required observation after reconciliation |
|---|---|
| Crash before commit or after commit before acknowledgement | Rollback leaves no partial effect. A committed duplicate is recognised and each protected subscriber commits one effect. |
| Confirmed send before checkpoint, lease loss or worker replacement | Checkpointed items stay complete. An uncertain item can repeat with its original identity. A stale worker cannot advance the cursor or overwrite a new owner. |
| Broker interruption, missing binding or lost receive lock | Uncertain sends stay traceable. Required routes fail visibly, readiness changes within budget and one receiver recovers per configured instance. |
| Slow storage, blocked publisher or throwing observer | Admission stays bounded, shutdown meets its deadline, successful work keeps its outcome and retries cannot consume all capacity. |
| Failed deadline, expired marker, late start or out-of-order stream | Timer policy and retained identities work across restart. Verify sequence 1, 3, 2, 2 commits 1, 2, 3 once under the configured ordering policy. |
| Dead-letter import and operator resume | Durable handoff precedes broker retirement. A repeated decision produces one audit record and only the failed endpoint executes again. |

### A3. Resolve the remaining performance questions

Use the [load driver](../perf/README.md), [comparison script](../perf/compare.py) and [review evidence](../perf/results/review.md) on a quiet dedicated host. Keep versions, disk, CPU and memory limits, workers, payloads, persistence, logging and clocks constant. Record other activity and broker-side metrics. Do not run the integration suite or a competing soak during latency comparisons.

- [ ] Rebuild the same driver against the Phase 5 reference `931bbdd`, the Phase 6 review baseline `b9d36db` and the candidate. Use separate outputs. Preserve the original comparison for Phase 6 and separately measure the cost of hardening versus Phase 6. Repeat an identical binary as a noise control. If run-to-run variation obscures the proposed tolerance, report the result as inconclusive.
- [ ] For each comparison use three rotating rounds of baseline, candidate disabled and candidate tuned. Offer 3,000 1 KiB events at each of 100 and 150 per second to one subscriber. Use eight publishers, four workers, an arrival queue of 2,048 and a tuned pool of four. The script supplies 100 warm-ups. Record p50, p95, p99 and the slowest run, including scheduled arrival, queue delay, send, effect and settlement. Retain failures.
- [ ] Repeat the original two-hour RabbitMQ workload at ten events/s on each revision being compared. Keep the clients alive, prefetch four, eight in-flight and eight waiting slots on the tuned candidate. Collect process samples each second. Keep forced collections confined to diagnostic checkpoints before and after timed traffic. Compare the two 15-minute sample windows and report the diagnostic endpoints separately.
- [ ] Measure distinct effects versus offered rate, then run the [overload and recovery profiles](../perf/README.md#recovery-and-soak) at twice the selected sustainable rate for one minute and half rate for five minutes. Repeat with interruption, process restart, slow storage and aged receipts. Verify purge progress across the supported stores and protection of pending, foreign, scheduled and quarantined work.

Build separate driver outputs using [comparing revisions](../perf/README.md#comparing-revisions). Set `$oldCommit` to the SHA of the source compiled into `$before`. Run from a clean candidate checkout. Repeat for each baseline and rate. The two soak commands are separate, sequential runs. Use a fresh output directory for each build pair.

```powershell
$before = 'artifacts/before/bin/Route66.Perf/release/Route66.Perf.dll'
$after = 'artifacts/after/bin/Route66.Perf/release/Route66.Perf.dll'
$candidateCommit = git rev-parse HEAD
$rabbit = @('--external', '--transport', 'rabbitmq', '--broker-version', '4.4')
python -B perf/compare.py --baseline $before --candidate $after --baseline-revision $oldCommit --revision $candidateCommit --budget-ms 2000 --tuning "--pool 4" -- @rabbit --count 3000 --rate 150 --payload 1024 --workers 4 --publishers 8 --arrival-queue 2048
dotnet $before @rabbit --revision $oldCommit --profile soak --duration 7200 --rate 10 --arrival-queue 64 --workers 4 --publishers 8 --warmup 1500 --heap-check
dotnet $after @rabbit --revision $candidateCommit --profile soak --duration 7200 --rate 10 --arrival-queue 64 --workers 4 --publishers 8 --warmup 1500 --heap-check --pool 4 --inflight 8 --queue-limit 8 --prefetch 4
```

### A4. Local acceptance criteria

| Gate | Pass condition |
|---|---|
| Delivery and ordering | All inputs accounted for. Zero missing acknowledged effects, duplicate protected effects, unexplained settlements or ordering violations. Report duplicate attempts and deliberate rejections separately. |
| Performance | For the declared workload, at least 10% more median sustainable throughput or 10% less median application CPU per effect. Every tuned p99 is within 2,000 ms. Disabled median throughput and p99 regress by at most 5% against the stated reference. A fixed-rate run alone cannot prove sustainable capacity. |
| Memory | For each process compare median managed heap in minutes 2–17 and 105–120. Require at least 810 samples per window and a final median no more than 10% above the initial one. Record generation-2 coverage and retained bytes after equivalent full collections. Missing full collections limit any conclusion about retention. |
| Resource bounds | Configured queue, permit, connection and channel limits hold. No outstanding callers, rentals or owned channels after graceful shutdown. Crashed leases become eligible again. Backlog drains within five minutes at half rate. |
| Operations | Demonstrate alert delivery and clearing, inspect and resume, backup restoration and rollback within the agreed objectives. Check authorised decisions and business outcomes independently. |

The [original comparison](../perf/results/review.md) found a 34.8% disabled p99 regression at 150/s on a noisy host. A 12-minute run showed +4.8% retained consumer heap with tuning. Neither observation closes the two-hour criterion. Record every missed limit and the affected configuration. Keep unproven tuning disabled. An inconclusive or failed configuration cannot receive a passing capacity claim.

- [x] Attach a sanitised local results table, raw artifact hashes, reproducible commands, open defects and explicit exclusions. Review the complete 9A diff for cloud changes. Record the local decision before merging. Do not proceed to 9B with unresolved correctness or security failures in its scope.

### 9A local decision · 18 December 2026

Implemented on `feature/production-readiness-09-local-certification` from the [Phase 8 merge](https://github.com/late4dtrain/route66/pull/55). See the [runner](../build/local-certification.md), [sanitised results](../perf/results/phase9a.md), [trial measurements](../perf/results/phase9a-runs.csv) and [package hashes](../perf/results/phase9a-packages.csv).

The final validation passed 2,232 Release tests with no skips, including 358 integration cases. It verified 188 required checks and all 114 Python tests. Earlier evidence is recorded separately. The disposable Docker services were removed after use. The original local simulator stayed running. Review against `d6df501` found no changes to the product, cloud workflows, deployment or Terraform.

**Decision.** Local delivery and recovery drills passed for the documented combinations. [Nine interruption controls](../perf/results/phase9a.md#interruption-investigation) isolated the missed 2,000 ms effect p99 objective to the three-second broker outage and publisher backlog. Keep tuning disabled. A [monitoring investigation](../perf/results/phase9a.md#monitoring) reproduced the previous timing miss before notification delivery. The sample receive failure alert now evaluates every 10 seconds. The one-minute firing hold, two-minute recovery hold and 74/149-second targets remain unchanged. Local production sign-off remains open.

The [performance runner](../perf/certify.py) implements the original controls, comparisons, two-hour soak windows, recovery profiles and cleanup checks. Only short profiles ran on this shared machine. Checkboxes in A3 refer to measurements on a reserved host. Release ownership, service objectives, the long measurements and the decision on scope for 9B remain outstanding.

## PR 9B Real Azure certification

**Two implementation PRs** · [Delivery order, matrix and acceptance criteria](phase-9b-temporary-azure-pr-tests.md)

First add the unprivileged container checks on every PR, including the Service Bus simulator, Azurite, SQL Server, Azure SQL Database container, PostgreSQL, RabbitMQ and MongoDB. Keep cloud access out of that change. After it merges, branch from updated `main` for the live work below. A missing subscription, access grant or cost decision blocks only the cloud stage.

### B1. Review infrastructure and access before use

- [ ] Confirm the authorised subscription, region, service tiers, resource lifetime, run budget, owner and cleanup contact. Use synthetic data, a dedicated existing empty test group and the separate [Terraform backend](../deploy/azure/terraform/README.md#state-and-prerequisites). Keep identity bootstrap, state and unrelated resources outside the test group.
- [ ] Review [existing infrastructure](../deploy/azure/terraform/main.tf), [integration workflow](../.github/workflows/integration-tests.yml) and [release workflow](../.github/workflows/release.yml). Preserve manual execution on trusted revisions, environment protection, scoped OIDC permissions, state locking, target checks and cleanup on failure. Require explicit Azure selection for manual certification. Test the local workflow path separately. Release automation must not silently lose its live checks.
- [ ] Keep PR validation credential-free. Use the existing [Terraform validation job](../.github/workflows/terraform-azure-plan.yml). Confirm the cloud job cannot run from untrusted PR code. Inspect the reviewed plan for unintended changes before provisioning. Use a separate non-publishing certification run from the protected branch once the required workflow is available there.

```sh
cd deploy/azure/terraform
terraform fmt -check -recursive
terraform init -backend=false -input=false -lockfile=readonly
terraform validate -no-color
```

- [ ] Record the exact candidate and workflow SHA. If the workflow requires the 9B merge to run from `main`, keep cloud certification pending after merge. Attach the subsequent run, decision and cleanup evidence to the PR or linked workflow summary. Do not treat merge as a live pass.

### B2. Prove the application identity and service settings

- [ ] Provision temporary Service Bus Standard, Table Storage and one disposable ACI group for SQL Server, PostgreSQL, MongoDB and RabbitMQ with its test process. Set up queues, topics, answer sessions, subscriptions, filters, dead-letter paths, tables and SQL schemas explicitly. Isolate setup privileges from runtime identities. Use the Phase 8 verifier against actual resources with read-only permissions.
- [ ] Test the [Service Bus credential integration](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) with a managed identity. Limit the delivery identity to sending and receiving and isolate entity administration. Test token acquisition and expiry. Track split sender and receiver roles, token renewal and loss or restoration of a required permission as separate drills. Confirm ordinary delivery works without provisioning rights and insufficient access fails. Record any separate Azure-hosted managed identity drill independently of GitHub federation.
- [ ] Require managed identity authentication for both native Azure services. Add the provider-owned credential path for [Tables](../src/Late4dTrain.Route66.Sagas.AzureTableStorage/AzureTableSagaStoreOptions.cs) and keep disposable ACI service credentials isolated from Azure access. Verify runtime permissions independently of Terraform OIDC. Reject connection-string fallback and shared keys for Azure services.
- [ ] Keep secrets in the protected execution environment. Mask sensitive outputs before any logging. Verify failure output, traces, test attachments and operator responses omit credentials, payloads and raw exception details.

### B3. Run the live matrix and canary

- [ ] Run the full isolated integration matrix with live Service Bus and Table Storage and all four container providers in ACI. Keep Azure SQL image compatibility in ordinary CI. Managed Azure SQL certification is outside this scope. Require complete TRX verification and independent evidence of endpoints, engines and identities. An emulator, local SQL container or Azurite cannot satisfy a cloud check.
- [ ] Prove command delivery, two independent subscribers, session ordering, query replies, batching, schedules, lock expiry after commit, dead-letter import, worker restart and audited resume. In Table Storage test exact saga keys, competing conditional updates, deadline fencing, maintenance scans and checkpoint replay.
- [ ] Start one canary, verify each required route with a synthetic effect, then add a second replica. Observe identity and endpoint isolation, shared backlog counts, listener recovery, stale probes, alert routing and dashboard clearance in the target monitoring system. Repeat the compatible reader deployment and rollback drill.
- [ ] Measure representative production traffic within the agreed cost and time bounds. Capture end-to-end latency, redelivery, lock loss, throttling and outstanding work against the target service objectives. Do not infer Azure capacity from local RabbitMQ or simulator timings.

### B4. Teardown and cloud acceptance criteria

- [ ] Before creation, retain the original deployment ID `ci-<run-id>-<attempt>`, target hash, region, run tags and protected backend reference. Preserve the original values on retries. Always request cleanup after pass, failure or cancellation. If the target differs, stop automatic destruction and reconcile the original target.
- [ ] Exercise interrupted-run recovery using [the existing procedure](../deploy/azure/terraform/README.md#migration-and-interrupted-runs). Verify ownership before removing leftovers. Confirm the temporary workers, ACI group, transfer blobs, Service Bus namespace, temporary storage account and other billable test resources are gone. Preserve the empty group, [reusable identity baseline](phase-9b-standard-github-runners.md), expiry records and state backend. Escalate any orphan to the named owner.
- [ ] Require passing live coverage, least-privilege operation, successful incident and rollback drills, an explicit capacity decision and verified cleanup. A failed test, skipped required mode, incomplete audit, missing evidence or cleanup failure leaves cloud sign-off open.

## Evidence and final decision

Keep one row for every advertised combination of package version, transport, store, authentication method and workload. Record separate local and Azure results. Fill this template from the actual runs.

| Candidate and configuration | Environment | Tests and reconciliation | Performance and recovery | Evidence and cleanup | Decision |
|---|---|---|---|---|---|
| [Phase 8 candidate and supported local combinations](../perf/results/phase9a.md) | Local | Functional validation passed | Short profiles only. Interruption latency missed. | Hashes verified, disposable services removed | Capacity and operational sign-off open |
| Pending 9B | Azure | Pending | Pending | Pending | Open |

## Risks, rollback and open questions

- **Stop conditions.** Pause new traffic on a missing effect, duplicate protected write, cross-owner operation, stale checkpoint, unhealthy mandatory dependency or secret exposure. Preserve receipts and work records. Reconcile ambiguous sends before any replay. Never clear a store to make a failed drill pass.
- **Rollback.** Withdraw the canary, restore compatible readers and prior settings, retain workers able to drain the committed format and verify health and backlog before resuming. Cloud teardown remains mandatory regardless of the application rollback decision.
- **Release scope.** Record pass, fail or unverified for each combination with a decision owner and next action. A local pass supports only the local claim. Real Azure support requires 9B evidence. Stable release tags, NuGet publication and production deployment are separate decisions outside these PRs.
