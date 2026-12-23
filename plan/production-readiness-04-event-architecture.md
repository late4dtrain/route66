# Phase 4 of 6 — Event architecture

**Implemented and verified locally · 17 December 2026 · Based on `main` at `6188c59` after [PR #49](https://github.com/late4dtrain/route66/pull/49)**

[Previous · Recoverability](production-readiness-03-recoverability.md) · [Next · Operations](production-readiness-05-operations.md)

## Objectives

Allow teams to run independently recoverable event subscribers in one host, deploy different contract versions safely and preserve event identity across retries, scheduled delivery and upgrades. Offer key-based ordering when a service needs it. Keep the simpler application-wide handler model available.

Use `DinnerIsReady` in the [broker demos](../demo/README.md). Two queues or subscriptions deliver the same event to `order-board` and `notifications`. An unavailable projection database delays only the board. A version 1 event still reaches the new board handler after deployment, even when it spent the deployment in a recovery store. An older update cannot overwrite a newer projection.

## Behaviour at the start of Phase 4

| Starting point | Effect on the design |
| --- | --- |
| [Handler registration](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66HandlerRegistration.cs) and [handler execution](../src/Late4dTrain.Route66.Core/Handling/HandlerRunner.cs) | Event handlers are global by type. They share a scope, transaction policy and ordered retry group. Preserve this for all unnamed registrations and Direct. |
| [Route registry](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66RouteRegistry.cs) and [execution policy registration](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/ExecutionPolicyRegistration.cs) | Provider snapshots freeze routes and selection. Keep one outgoing route per operation and type. Only inbound event endpoints gain a selector. |
| [Message type names](../src/Late4dTrain.Route66.Core/Messaging/MessageTypeNames.cs), [CloudEvent reader](../src/Late4dTrain.Route66.Core/Messaging/AmqpCloudEventReader.cs) and [handler context](../src/Late4dTrain.Route66.Core/Abstractions/Handlers/IMessageContext.cs) | Explicit names exist. Alias handling, validated metadata and handler access to the original source and time need additive contracts. |
| [Stored ordinary messages](../src/Late4dTrain.Route66.Outbox/OutgoingBatch.cs) and [saved saga sends](../src/Late4dTrain.Route66.Sagas/UnsentMessages.cs) | Ordinary replay uses registered wire names. Saga replay currently matches CLR and assembly names. Retain readers for both formats throughout migration. |

Use [phase 1](production-readiness-01-correctness.md) required-handler validation, [phase 2](production-readiness-02-reliable-publishing.md) durable records and phase 3's endpoint identity and replay. Implement contract fixtures alongside the earlier phases. Activate isolated consumers only when each selected store and replay path honours endpoint identity.

## Technical decisions

### One logical endpoint per independent subscription

A named endpoint is an opt-in binding between a stable, case-sensitive consumer name, a physical queue or subscription, an explicit set of event handlers and a policy. Multiple event types can share one endpoint. All replicas use the same name and consumer source. An endpoint can have multiple handlers when the caller wants them to share an attempt.

| Consumer | Physical source | Example policy |
| --- | --- | --- |
| `order-board` | Service Bus subscription `board` or RabbitMQ queue `board` | Require a handler, protect the database write, defer a transient outage. |
| `notifications` | Subscription or queue `notifications` | Require a handler, persist an outgoing notification and use the event identity for idempotency. |
| Unnamed | Existing routes or Direct | Continue resolving the current global handler collection and existing receipt keys. |

- Expose `Endpoint(name)` on broker event receive declarations before `From(...)`. Scope `WithHandler` to that endpoint. Register an endpoint-specific factory or descriptor using normal DI lifetimes. Do not add these registrations to the global handler collection. Support explicit factories and decorators. Preserve ordinary unkeyed registration and public handler interfaces.
- Keep one receiver per physical queue or subscription. Reject two independent endpoint names on the same physical source, conflicting settings for one name, accidental mixed named and unnamed registrations on one receiver, and named registrations on commands or queries. Require a separate binding for every independent copy.
- Use phase 3's stable ID for recovery addressing. For opted-in isolation, derive a versioned delivery key from logical endpoint plus the original producer identity using length-delimited fields. Preserve the receiving application's existing owner for worker discovery. Apply the scoped identity to cache, reservation, duplicate recovery, saga input receipts and history. Derive the scoped key exactly once from the stored producer tuple, including on replay. Never rehash a scoped receipt as a new producer ID. Keep legacy bytes for unnamed routes. Never change public message IDs, producer source or correlation to obtain isolation.
- A saga mapping explicitly joins one endpoint. A workflow processes related events under one mapping identity across lifecycle roles. Require distinct stable saga names for independent workflows. Reject ambiguous registration instead of sharing state accidentally. Keep saga semantics in Sagas and saga DI.

### Contracts and event metadata

Treat the explicit wire name as the durable contract identifier. Consumers may register a previous name as an alias or map it through a deterministic version converter to their selected current contract. Each endpoint must have exactly one path per accepted name. Preserve original event identity and occurrence time. Read old versions before starting to publish new ones.

An immutable metadata view exposes source, CloudEvent type and time, subject, schema identifier, correlation, causation and approved extension values. Distinguish an inferred receive time from a supplied occurrence time. Represent Direct's unavailable broker fields explicitly. Use additive context accessors or a companion interface. Existing custom contexts and transports must still compile.

## Implementation checklist

### 1. Isolate endpoint registration and execution

- [x] Keep the existing [whole-group retry test](../src/Late4dTrain.Route66.Direct.Tests/DirectRecoverabilityTests.cs) and add [subscriber isolation tests](../src/Late4dTrain.Route66.Core.Tests/EventEndpointTests.cs). Cover repeated `AddRoute66`, registration order, late additions, factories, mixed transports, startup validation and provider snapshots.
- [x] Extend the [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqRoute66BuilderExtensions.cs) and [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusRoute66BuilderExtensions.cs) grouping and configuration paths. Resolve endpoint identity from trusted configuration. Reject a message header attempting to select another handler set.
- [x] Pass immutable endpoint information through the processor to [delivery information](../src/Late4dTrain.Route66.Core/Execution/DeliveryInfo.cs). Add neutral endpoint-aware selectors alongside the existing type-only delegates. Resolve policy precedence as endpoint and contract, endpoint default, existing contract override, then application default. Fail overlapping transactional selections within a group. Preserve one ordinary transaction owner.
- [x] Bind handler factories and [duplicate recovery](../src/Late4dTrain.Route66.Core/Handling/HandlerGroup.cs) to the same endpoint. Use fresh DI scopes on each retry. Preserve ordered execution within a group. Reuse the normal execution policy, independent adapter and capture contracts. No named feature checks in Core or shared DI.
- [x] Extend [receipt identity and subscriber-change tests](../src/Late4dTrain.Route66.Inbox.Tests/NamedEndpointReceiptTests.cs). Verify two distinct receipts, one per endpoint, across parallel deliveries, replica restarts, cache hits and replay. Load a pending phase 3 retry across the cutover. Verify that the worker still discovers both endpoints under the same owner, selects the intended handler set and honours the migrated receipt.

### 2. Accept older contracts and validate fresh events

- [x] Add endpoint-scoped allowlists for aliases, schema IDs, media types and ordered converters. Reject collisions, cycles, ambiguous paths and mismatched command/event kinds at startup. Match only registered types. Do not resolve arbitrary CLR names, fetch schemas from message URLs or discover installed features through assembly scanning.
- [x] Resolve envelope identity, accepted type and media type first. In strict mode require a non-empty producer source and ID before duplicate detection. Keep the current permissive fallback by default. Test two producers reusing `42` and a missing source.
- [x] Run pure conversion, deserialization and required-field validation once per fresh delivery, before opening the write transaction. Preserve read-only duplicate probes and the current competing-commit rule when decoding fails. Keep ordinary reservation, callback, commit, disposal and dispatch in their existing order. Reuse the materialised message across local retries. Provide a stable rejection reason without payload data.
- [x] Extend [JSON validation tests](../src/Late4dTrain.Route66.Core.Tests/EventEndpointTests.cs) with missing and miscased required fields, additive optional properties, invalid values, unknown future versions and custom serializers. Keep [default JSON behaviour](../src/Late4dTrain.Route66.Serialization.SystemTextJson/SystemTextJsonMessageSerializer.cs) compatible when validation is disabled.
- [x] Add an explicit outgoing migration map to [OutboxDispatcher](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs) for ordinary, producer and scheduled records. Scope each mapping by operation and old wire name. Keep it separate from inbound aliases. Test a withdrawn version 1 route, a compatible registered replacement and quarantine when no safe mapping exists.
- [x] Teach saga replay to resolve a versioned wire-name record against the route catalogue. Accept old CLR names through explicit legacy mappings, including generics. Add versioned, pure state migrations before a saga step and persist the upgraded state only on a successful version-checked save. Keep unknown versions recoverable. Exercise pending outbox, scheduled, deferred, terminal and saga records from the previous release.

### 3. Preserve metadata and support filtering

- [x] Extend [envelope creation](../src/Late4dTrain.Route66.Core/Messaging/MessageEnvelopeFactory.cs) and both broker readers and writers. Validate allowed extension names, primitive types and byte budgets. Reserve system fields. Propagate only configured keys to child messages. Generate a new child ID and keep parent causation. Store approved metadata with each durable snapshot. Preserve supplied event time on resend and link recovery traces to the originating operation. For legacy snapshots, mark missing occurrence time as unknown. Never infer it from the schedule deadline or dispatch time.
- [x] Add type and subject filtering to the deployment manifest. Include supported aliases in broker rules during upgrades. Verify Service Bus rules and RabbitMQ bindings separately. Leave custom resources intact. Use an explicit endpoint-local predicate for additional filtering of validated metadata. A deliberate exclusion records `filtered` separately from unhandled or rejected and cannot conceal pending duplicate recovery.
- [x] Provide a narrow optional callback decorator for validation of business rules or telemetry using existing scoped handler registration. It must preserve cancellation, independent handler classification and exceptions. Do not let middleware replace reservation, settlement or invoke a handler twice.

### 4. Offer explicit per-key ordering

- [x] Define a stable stream key and monotonic sequence in the event contract. Add an opt-in Service Bus session sender and session-aware event receiver distinct from query answer sessions. For RabbitMQ document a deterministic key-to-queue partition map, single active processing per partition and a coordinated drain before repartitioning.
- [x] Protect each projection with an application-owned sequence check in its enlisted transaction. Apply the next version, count stale versions as deliberate skips and defer gaps through phase 3. A permanent gap raises a repair signal after the configured budget. Exercise a delayed predecessor, concurrent replicas and a hot key. Do not promise cross-key order or infer order from timestamps.
- [x] Update demos, public API guides, [dependency diagram](../README.md#package-dependencies) and upgrade examples. Verify minimal Direct, both provider-specific subscribers and combined receipt, saga and recovery consumers. Extend architecture checks and the smoke matrix. Existing solution projects and release components cover the changes. Preserve target frameworks and production friend boundaries.

## Acceptance criteria

| Scenario | Pass condition |
| --- | --- |
| Board fails, notifications succeeds | Only the board retries. Each endpoint sees its own handlers. Two replicas produce one protected effect per endpoint. |
| Legacy global fan-out, commands, Direct and queries | Existing resolution, exception types, cache keys, cancellation and retry tests remain green. |
| A version 1 event or saved send meets version 2 code | One deterministic upgrade, original IDs and any recorded occurrence time, successful replay across a CLR rename. A legacy record can explicitly lack a time. Invalid required data triggers no business write. |
| Missing identity under strict mode or filtered subject | Distinct, observable outcomes. No false duplicate, silent unhandled acknowledgement or hidden pending recovery. |
| Versions 1, 3, 2 and 2 again | The projection applies 1, 2, 3 exactly once under its transaction. Other keys continue while 3 waits. |

## Verification

Use xUnit theories, AutoFixture, Given/When/Then/And BDDfy fixtures and Shouldly exact exception assertions. Include previous-release payload files and provider snapshots in component tests. Run from the repository root.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark live tests `[Trait("Category", "Integration")]`. On isolated brokers and stores run `dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory test-results`. Verify every enabled suite and the new cross-version and ordering cases in the [integration results](../.github/workflows/integration-tests.yml). Unit tests require no Azure credentials.

## Local verification record

| Area | Result on 17 December 2026 |
| --- | --- |
| Build and tests | The Release build finished with zero warnings and errors. All 1,312 component tests passed. The full suite passed 1,631 tests across nine assemblies, including 319 integration cases. Zero failed or skipped. All 93 required integration checks passed. Formatting verified 747 files. |
| Subscriber isolation | [Core tests](../src/Late4dTrain.Route66.Core.Tests/EventEndpointTests.cs) covered provider snapshots, retry precedence, conversion, strict validation, filtering and duplicate recovery. [Receipt tests](../src/Late4dTrain.Route66.Inbox.Tests/NamedEndpointReceiptTests.cs) exercised concurrent replicas, split transaction owners, cold restarts and a saved Phase 3 retry with and without explicit receipt reconciliation. |
| Contracts and metadata | [AMQP and callback tests](../src/Late4dTrain.Route66.Core.Tests/EventMetadataTests.cs) verified byte limits, malformed identity fields, propagation, custom serialization, cancellation and observer errors. [Worker replay](../src/Late4dTrain.Route66.Recovery.Tests/EventReplayTests.cs) retained excluded work, restored original attributes and linked the original trace. |
| Saved work | [Outbox fixtures](../src/Late4dTrain.Route66.Outbox.Tests/Fixtures/SavedContractFixture.cs) exercised ordinary, producer and scheduled sends. [Saga contract tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaStateStoreContractTests.cs) exercised terminal replay after a CLR rename. [State migrations](../src/Late4dTrain.Route66.Sagas.Tests/SagaStateMigrationTests.cs) covered conditional saves and unsupported versions. Provider runs used SQL Server 2022, PostgreSQL 17, MongoDB 7 and Azurite for Azure Tables. |
| Per-key ordering | The [enlisted projection](../src/Late4dTrain.Route66.Inbox.Tests/Fixtures/OrderedProjectionFixture.cs) applied versions 1, 2 and 3 once, with a delayed predecessor, a stale version, competing replicas and a permanent gap. [RabbitMQ 4.4](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqEndpointBrokerTests.cs) verified independent subscriptions and delayed replay. The [local Service Bus simulator](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusEndpointNamespaceTests.cs) verified ordered session delivery and version and subject rules. Live Azure services were outside this run. |
| Distribution | All 47 Python tests passed. Smoke checks validated 31 MIT packages, 22 component versions and 26 consumer builds. The [broker demos](../demo/README.md#one-event-two-independent-subscribers) built successfully. Offline host checks exercised the RabbitMQ registration and both Service Bus registration paths during a simulated outage. |

### Review against main

- A custom named receiver now inherits application and type-specific transaction policies. Duplicate recovery uses only its own endpoint key. [Endpoint regressions](../src/Late4dTrain.Route66.Core.Tests/EventEndpointTests.cs) also cover multiple filters and validators, callback failures, cancellation and recovery of already committed deliveries. Unsupported replay requests retain the synchronous validation behaviour of the original API.
- [Metadata regressions](../src/Late4dTrain.Route66.Core.Tests/EventMetadataTests.cs) protect saved send identities and root correlation IDs, check existing JSON snapshots and reject malformed producer identity fields before receipt lookup.
- [Service Bus tests](../src/Late4dTrain.Route66.AzureServiceBus.Tests/ServiceBusEndpointTests.cs) cover incompatible session settings through accepted aliases, existing entities and subject-specific rules.
- [Saga replay](../src/Late4dTrain.Route66.Sagas.Tests/SagaContractTests.cs) and [outbox replay](../src/Late4dTrain.Route66.Outbox.Tests/SavedContractTests.cs) distinguish ambiguous saved contracts from unrelated Direct routes. Converter failures keep payload details out of worker logs. [Worker tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaOutboxOwnershipTests.cs) verify that a full page of unsupported batches cannot starve eligible records.
- Both broker demos reject blank dish names before storing orders or sending commands.

### Operational decisions

Named subscriptions use keyed DI. Unnamed deliveries retain their existing receipt keys. Application-defined extensions use bounded strings and propagate only by explicit selection. A stored event excluded by a changed filter stays available for operator repair unless a committed duplicate is confirmed. Stream sequences are positive and the initial projection version is zero. Service Bus sessions are opt-in. RabbitMQ partition selection and the transactional projection update belong to the application.

The production package dependency graph and provider schemas remain unchanged. The test projects include earlier payload fixtures and the broker demos use volatile test stores. Real deployments need durable receipts and recovery, and the sequence update must commit with the business effect. See the [event endpoint guide](../README.md#named-event-endpoints) and [deployment checks](../build/broker-routes.md#version-and-subject-filters).

## Rollout, rollback and open questions

Install compatible readers and rules before new writers. Drain or explicitly migrate old unnamed receipts and pending retries before switching endpoint identity. There is no safe automatic split of one historical receipt into two independent histories. Record a cutover boundary per consumer and reconcile in-flight events. Never run competing old and new receiver models on the same queue.

Canary one event family, then enable filtering and ordering independently. For rollback stop new-version writers, retain converters until queues and stores have drained, and restore prior routing only after reconciling receipt ownership. Agree on the supported version window, metadata budget, key partition count and gap timeout per deployment. Historical replay for a new subscriber requires a separately retained event source and remains outside this phase.
