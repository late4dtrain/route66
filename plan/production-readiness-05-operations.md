# Phase 5 of 6 — Operations

**Implemented and verified locally · 17 December 2026 · Based on `main` at `dcfac75` after [PR #50](https://github.com/late4dtrain/route66/pull/50)**

[Previous · Event architecture](production-readiness-04-event-architecture.md) · [Next · Performance](production-readiness-06-performance.md)

## Objectives

Make it possible to distinguish a quiet subscriber from a disconnected one, detect accumulating work before the business deadline, and resume one failed delivery with a recorded operator decision. A host should be able to install health checks without enabling an administrative endpoint. No runtime should need broker management permissions to deliver an ordinary message.

Use an incident exercise as the release test. The `order-board` subscription stops progressing while `notifications` remains healthy. The on-call engineer must identify the affected endpoint and failure stage, restore its dependency, preview and resume one quarantined item, and verify the original business effect without sending another notification.

## Dependencies and technical decisions

| Input | Use in this phase |
| --- | --- |
| [Phase 1](production-readiness-01-correctness.md) | Read the transport's receiver lifecycle snapshot, configured endpoint identity, transition time and cause. Separate callback, settlement and subscription failures. |
| [Phase 2](production-readiness-02-reliable-publishing.md) | Observe committed operations, due schedules, availability, lease ownership and dispatch progress. Exclude future schedules from overdue counts. |
| [Phase 3](production-readiness-03-recoverability.md) | Query feature-owned recovery summaries. Delegate import, conditional resume and audit recording to their owning implementations. No direct writes to private provider tables from the management layer. |
| [Phase 4](production-readiness-04-event-architecture.md) | Use logical endpoint identities for isolation, authorisation, filters and metrics. Support legacy unnamed routes through stable configured aliases. |
| [Existing telemetry](../src/Late4dTrain.Route66.Core/Diagnostics/Route66Metrics.cs) and [saga instruments](../src/Late4dTrain.Route66.Sagas/SagaMetrics.cs) | Reuse the Route66 meter, activity source and provider lifetime. Preserve instrument names, units and existing log IDs. |
| [Phase 6](production-readiness-06-performance.md) | Establish bounded labels and sample costs for admission waits, in-flight work, cleanup age, confirmations, throttling and circuit state. The tuning controls belong to phase 6. |

### Package ownership

Keep diagnostics on the existing [Route66 meter](../src/Late4dTrain.Route66.Core/Diagnostics/Route66Telemetry.cs). Each transport and feature produces its own observations. Provider-specific aggregation queries live beside the relevant storage driver. Define narrow optional capabilities alongside existing public contracts. A custom store without support must report unavailable data.

The [Operations runtime](../src/Late4dTrain.Route66.Operations/README.md) depends only on Core. The [DI package](../src/Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md) provides polling, metrics and tagged health checks. The [Recovery bridge](../src/Late4dTrain.Route66.Operations.Recovery/README.md) binds inspection, import and conditional repair to configured broker endpoints. Only the [optional HTTP adapter](../src/Late4dTrain.Route66.Operations.AspNetCore/README.md) targets `net10.0` and depends on the ASP.NET Core shared framework. The other three target `netstandard2.1`. No transport or store package depends on Operations.

### Health semantics

| Signal | Proposed decision |
| --- | --- |
| Liveness | Report whether the process can run its own check. A slow store or broker outage alone must not trigger a restart loop. |
| Readiness | Require configured mandatory receivers to be active and required workers to have initialised successfully. Fail on persistent loss, startup timeout, stale required observations or shutdown. Report a bounded cause and transition time. |
| Degraded | Optional receiver unavailable, backlog approaching its budget or a transient dependency failure within the recovery grace period. Preserve capacity for unaffected endpoints. |
| Unknown | An unsupported probe, unavailable management permission or expired sample provides no evidence of zero backlog. Expose availability and observation time separately. |

A running receiver with no traffic remains healthy. Report a short pressure pause as degraded. Fail readiness on a required receiver paused beyond the grace period or paused for invalid registration. Observe recovery without initiating resubscription from the health check. Use worker sweep completion, including an empty sweep, to assess freshness. Separate freshness from progress when eligible work exists. Configure startup, recovery and stale-sample windows relative to actual polling intervals. Document that an HTTP readiness failure alone does not pause a broker receiver. Any intake change must use its lifecycle API.

## Implementation checklist

### 1. Define the measurement contract and collect snapshots

- [x] Inventory [existing spans and instruments](../README.md#tracing-and-metrics), label values and [log event ranges](../README.md#log-events). Specify each proposed measurement's unit, reset behaviour, ownership, aggregation and data source before implementing it.
- [x] Introduce a timestamped immutable snapshot with available, unavailable and stale states. Poll using an injected `TimeProvider`, bounded timeouts, jitter and one outstanding operation per source. Avoid network or database I/O from a synchronous metric callback or an HTTP scrape. Cancel workers promptly and dispose registrations with the host.
- [x] Collect local receiver state, active callbacks, settlement operation and result, last successful sweep, attempts and lease losses. Add feature-owned, read-only queries for due count, oldest due time, quarantined count, oldest expired receipt and completed purge count. Use indexed owner and status filters, bounded scans or explicitly labelled estimates. Repeated reads must never claim work, renew leases or extend retention.
- [x] Include [Inbox cleanup](../src/Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/InboxCleanupService.cs), [Outbox draining](../src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/OutboxWorker.cs) and [saga resending](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaUnsentMessageResendService.cs). Report overdue schedule age from the original due time even after rescheduling. Distinguish that from the age of the oldest currently eligible retry.
- [x] Make broker queue depth, subscriber backlog and dead-letter depth optional external observations. Use read-only broker monitoring integrations or infrastructure exporters. Mark values unavailable when permissions are absent. Keep native queue lag separate from Route66's durable pending work.

| Proposed measurement | Unit and aggregation | Diagnostic question |
| --- | --- | --- |
| `route66.receiver.active` | 0 or 1 per replica and endpoint, sum by endpoint | Does any replica have an active consumer? |
| `route66.worker.last_success_age` | Seconds per worker, maximum by role | Has a sweep stopped completing? |
| `route66.work.due` and `route66.work.oldest_due_age` | Items and seconds per logical store owner | Is eligible work accumulating? |
| `route66.work.quarantined` | Items per owner and work kind | Is intervention needed? |
| `route66.receipts.oldest_expired_age` | Seconds per owner | Is cleanup falling behind? |

Use one logical reporter per shared store or deduplicate identical owner-level samples in the dashboard. Never sum replica copies of the same backlog. Use configured bounded endpoint aliases, work kind and enumerated outcomes. Exclude raw keys, message IDs, error text, untrusted headers, credentials and customer identifiers. Keep correlation in controlled traces and logs.

### 2. Integrate health checks and broker authentication

- [x] Offer opt-in `IHealthCheck` registration with distinct liveness and readiness tags. Return sanitised per-component results and a documented aggregate status. Test producer-only, Direct-only, unnamed and named consumers, delayed initialisation, failed probes, graceful drain and multiple service providers.
- [x] Add Service Bus registration by fully qualified namespace and supplied `TokenCredential` or factory, including an example with managed identity. Preserve connection-string overloads. Update [client caching](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusClientCache.cs) to distinguish credential and client-options registrations. Keep [administration](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusAdministrationClientFactory.cs) explicitly separate. Retain entity uniqueness checks across authentication modes.
- [x] Support an explicitly configured RabbitMQ client factory in [transport DI](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqConnectionCache.cs). Keep publishing and receiving connections separate. Define ownership and cache identity before enabling custom TLS or recovery settings. Never log factory configuration.
- [x] Add a configurable, allowlisted reply-destination policy and public error mapping where [query failures](../src/Late4dTrain.Route66.Core/Receiving/ReceivedMessageProcessor.cs) cross trust boundaries. Cover temporary RabbitMQ reply queues and Service Bus answer sessions. Preserve existing query behaviour by default. Ensure an invalid destination cannot cause an endless reply retry.

### 3. Provide an optional management API

- [x] Begin with an in-process facade exposing endpoint status, paged failed-work summaries and replay preview. Scope every request to the authenticated caller's allowed owner and endpoint. Return a stable opaque record ID, revision, work kind, bounded reason, attempts and timestamps. Omit message bodies, stack traces, connection details and raw saga state.
- [x] Make HTTP routing an explicit host call. Require a host-supplied authorisation policy. Separate inspect, dead-letter import and resume permissions. Default to read-only with no public routes automatically mapped. Bound page sizes, request duration and concurrency. Reject unregistered destinations and cross-owner lookups without disclosing their existence.
- [x] Implement single-item resume using the phase 3 command with an expected revision, operation ID and operator reason. Recheck permission at execution. Atomically persist the transition and audit intent in the owning store or use its durable command log. On ambiguity look up the previous result. A successful request reports accepted work and a status reference, never successful downstream delivery.
- [x] Add bounded dead-letter import with explicit source and endpoint mapping. Reuse the durable handoff before native acknowledgement. Keep replay separate from import. Refuse bulk replay, arbitrary destination overrides, payload edits and permanent deletion in the first version. Verify abort and restart with an incomplete import.

### 4. Deliver monitoring and incident guidance

- [x] Provide example dashboards for end-to-end latency, consumer availability, handler versus settlement errors, oldest pending work, quarantine, saga conflicts, retries and cleanup. Include empty, unavailable and stale data examples. Document per-owner aggregation and a way to trace a delayed replay without retaining payloads.
- [x] Define configurable alert rules. Page when all required replicas remain inactive beyond recovery grace or overdue age exceeds the service objective. Warn on sustained backlog growth, missed sweeps, repeated lease loss, expired receipts and new quarantines. Add recovery thresholds to avoid flapping. Document the owner and action for each alert.
- [x] Walk through consumer loss, unknown contract, expired lease, scheduled backlog and poison-message incidents. For each, identify evidence, stabilisation, repair, preview, authorisation, resume, reconciliation and escalation. Use synthetic events in the [mixed demo](../demo/mixed/README.md). Keep operational credentials outside source control.
- [x] Add proposed packages to [the solution](../src/Route66.slnx), release components, [dependency graph](../README.md#package-dependencies), [architecture checks](../.github/scripts/tests/test_architecture.py) and [package smoke tests](../.github/scripts/smoke_packages.py). Compile minimal Direct, one transport, one provider with health checks, and the combined ASP.NET host. Keep production friend access within each component.

## Acceptance criteria

| Exercise | Required evidence |
| --- | --- |
| Idle receiver, cancelled consumer and restored connection | Idle stays ready. Cancellation changes readiness within the configured bound. Recovery restores one active subscription. Liveness remains stable. |
| Two replicas observe ten due rows and a future schedule | The shared dashboard reports ten due items. A failed observation becomes stale. The schedule contributes nothing until due. |
| Handler commits and broker completion fails | Separate handler and settlement results, a traceable delivery attempt and one protected business effect after redelivery. |
| Unauthorised caller, wrong owner, stale revision and repeated operation ID | No unauthorised state changes or payload disclosure. One accepted transition and a durable audit record for the authorised operation. |
| Stop after accepting resume and before delivery | A worker resumes the same identity. Operators can follow completion or renewed quarantine. Other endpoints remain untouched. |
| Optional packages removed | Existing registrations, default credentials, message handling, cancellation, transaction order and query behaviour remain compatible. |

## Verification

Extend [meter tests](../src/Late4dTrain.Route66.Core.Tests/MetricInstrumentTests.cs), [log contract tests](../src/Late4dTrain.Route66.Core.Tests/LogEventTests.cs), transport telemetry and provider isolation fixtures. Use xUnit theories, AutoFixture, BDDfy Given/When/Then/And and Shouldly exact exception assertions. Simulate clocks, SDK clients, authorisation and exporter failures without real credentials.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark external tests `[Trait("Category", "Integration")]`. Run `dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory test-results` in an isolated environment. Follow [CI result verification](../.github/workflows/integration-tests.yml) for each enabled suite. Check the incident exercise on both brokers and each supported durable recovery provider. Capture redacted telemetry, actual detection and recovery time, missing services and skipped cases.

## Local verification record

| Area | Evidence on 17 December 2026 |
| --- | --- |
| Build and tests | Clean Release build with zero warnings or errors. All 1,450 component tests passed. The full suite passed 1,787 tests in ten assemblies, including 337 integration cases. No failures or skips. All 101 required checks passed. Formatting verified 793 files. |
| Receiver lifecycle | [RabbitMQ loss and recovery](../src/Late4dTrain.Route66.RabbitMq.Tests/Fixtures/RabbitMqReceiveBrokerFixture.cs) detected two interruptions in 20 and 46 ms and restored a single consumer in 6.028 and 6.018 seconds. The [Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusEndpointNamespaceTests.cs) observed a pause in 2 ms and resumed in 2.079 seconds. These are local probe timings before health polling and scrape delay. |
| Health and metrics | [Clock-driven tests](../src/Late4dTrain.Route66.Operations.Tests/ObservationTests.cs) cover quiet activity, registration failures, cancellation, recovery grace, stale reads, shutdown, provider isolation and blocking callbacks. Instrument and log inventories match the root README. |
| Stores | [Two-replica checks](../src/Late4dTrain.Route66.Outbox.Tests/Fixtures/OutboxWorkFixture.cs) read shared work on SQL Server, PostgreSQL and MongoDB without claiming it. Concurrent SQL Server setup preserves existing rows and indexes across eight missing-index combinations. Saga reads use bounded estimates. Azure Tables tests used Azurite. |
| Repair | The [incident fixture](../src/Late4dTrain.Route66.Operations.Tests/Management/IncidentTests.cs) exercised an isolated board failure, authorised preview and resume, restart before delivery, decision lookup and exactly one board and notification effect. PostgreSQL, SQL Server and MongoDB exercises passed. Both broker suites exercised native import. [HTTP tests](../src/Late4dTrain.Route66.Operations.Tests/Management/HttpTests.cs) cover opt-in routing and permissions. |
| Mixed demo | Synthetic orders ran with isolated simulator names and temporary RabbitMQ. The first order completed in 5.14 seconds. The kitchen completed while the bar was offline. The waiting order reached served 2.59 seconds after bar restart. No operational secrets were recorded. |
| Distribution | 49 Python tests passed. Release and smoke checks verified 35 MIT packages, 25 component versions and 30 consumer builds, including a web-only package consumer and a combined host. |
| Monitoring | Parsed the [dashboard](../docs/operations/dashboard.json) and [alert rules](../docs/operations/alerts.yml). The PromQL parser accepted 19 panel queries and nine alert expressions. The [runbook](../docs/operations.md) covers thresholds, reconciliation and rollback. |

### Review against main

- [Readiness and polling](../src/Late4dTrain.Route66.Operations.Tests/ObservationTests.cs) keep a failed mandatory component unready through probe outages. A change of failure cause preserves the original grace period. Polls account for elapsed read time. Completed failures release their slot without invoking obsolete cancellation callbacks. The 30 monitoring tests passed in six successive Release runs.
- [Management deadlines](../src/Late4dTrain.Route66.Operations.Tests/Management/AuthorizationTests.cs) remain bounded when a cancellation callback blocks. Saturated requests receive consistent responses across registered and unregistered scopes. [Recovery tests](../src/Late4dTrain.Route66.Recovery.Tests/RecoveryStoreTests.cs) cover invalid audit text and a resume from a replica whose clock trails the previous decision.
- [MongoDB inbox](../src/Late4dTrain.Route66.Inbox.Tests/MongoDbInboxTests.cs) and [outbox](../src/Late4dTrain.Route66.Outbox.Tests/MongoDbOutboxTests.cs) tests exercise malformed owners, timestamps, IDs, reservations and quarantined records. [Recovery observations](../src/Late4dTrain.Route66.Recovery.Tests/MongoRecoveryShapeTests.cs) check stored identity before counting a row. [Saga timestamps](../src/Late4dTrain.Route66.Sagas.Tests/SagaOutboxOwnershipTests.cs) follow the configured clock in memory.
- [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqOperationsTests.cs) replaces closed connections on the next operation when SDK recovery is disabled. Both transports reject malformed Unicode in query destinations and fall back to a safe public error when a mapping is invalid.
- The [missed sweep rule](../docs/operations/alerts.yml) detects workers that never completed their first sweep. Check the local exporter conventions before enabling notifications.

### Deployment limits

The measurements describe local runs. Real Azure credentials, managed identity token exchange, hosted Grafana rendering and production Prometheus delivery were outside verification. Token and client-factory behaviour used offline clients. The Prometheus container download failed, so YAML and PromQL parsers checked the examples. Confirm exporter naming and time budgets in the target environment. The management bridge handles incoming recovery. Outgoing and saga quarantine commands stay with their owning features.

## Rollout, rollback and risks

Deploy observations first and measure query cost against a control replica. Enable health checks in reporting mode before connecting readiness to deployment decisions. Introduce read-only inspection next. Enable state changes for an explicitly authorised group only after a replay drill and audit reconciliation.

To roll back, unmap write routes, reconcile accepted operations, then disable polling or checks independently. Leave durable workers and audit history intact. Retain existing authentication configuration until the replacement path is verified. Agree on service objectives, maximum label counts, audit retention and which endpoints are mandatory. Poorly chosen readiness thresholds can withdraw healthy capacity during a shared outage.
