# Phase 2 of 6 — Reliable publishing

**Implemented and verified locally · 17 December 2026 · Based on `main` at `c240a1c` after [PR #47](https://github.com/late4dtrain/route66/pull/47)**

[Previous · Correctness](production-readiness-01-correctness.md) · [Next · Recoverability](production-readiness-03-recoverability.md)

## Objectives

An API saves an order and publishes `OrderPlaced`. A crash between those operations can leave a committed order with no event. Give APIs and background jobs a way to commit application changes, immediate messages and future deliveries together. A caller retrying the same operation after a lost response must be able to establish whether it committed.

Deliver three entry points for the same persistence model. Route66 can own a transaction, join an application transaction, or stage work through an existing EF Core transaction. Ordinary handlers enrolled in the outbox also need an explicit transaction-bound scheduling API.

Keep delivery **at least once**. A send can succeed before the worker records progress. Preserve message IDs on replay and require idempotent effects at the consumer. HTTP calls, another database and writes that omit the supplied session stay outside this guarantee.

## Current behaviour and dependencies

| Starting point | Constraint for the implementation |
| --- | --- |
| [HandlerOutbox](../src/Late4dTrain.Route66.Outbox/HandlerOutbox.cs) and [outgoing capture](../src/Late4dTrain.Route66.Core/Execution/OutgoingCaptureScope.cs) | The capture exists during an enrolled callback. Keep the order of receipt lookup, deserialization outside the transaction, atomic reservation, callback, commit, disposal and dispatch. |
| [Route66Router](../src/Late4dTrain.Route66.Core/Routing/Route66Router.cs) and [OutgoingBatch](../src/Late4dTrain.Route66.Outbox/OutgoingBatch.cs) | Top-level publications go straight to the transport. Reuse route checks, capture and JSON snapshots for explicit producer operations. Existing router scheduling and withdrawal keep their immediate transport semantics. |
| [Store contracts](../src/Late4dTrain.Route66.Outbox/IOutboxStore.cs) and [OutboxDispatcher](../src/Late4dTrain.Route66.Outbox/OutboxDispatcher.cs) | All providers implement one transaction contract. The transaction owner controls commit, rollback and disposal. Reuse owner isolation, leases, cursor checks, registered-route replay and manual draining. |
| [Outbox registration](../src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/OutboxRoute66BuilderExtensions.cs) | Omitting contract filters selects all ordinary handlers. A producer-only service needs a way to register the store and worker without changing incoming policy selection. |

Use phase 1's required-route checks where enabled. Require a stable application `Source`, equivalent routes and serializer settings across replicas, provisioned storage and a running worker or explicit drain loop. A publishing service can be built and tested independently of a live broker.

## Technical decisions

### Transaction ownership and caller results

Outbox owns the producer API. The providers and EF Core adapter supply driver-specific overloads.

| API | Who controls the transaction | Expected outcome |
| --- | --- | --- |
| `IProducerOutbox.ExecuteAsync` | Route66 starts a transaction, reserves the operation, then invokes a callback with a writer and the active provider session. | Return `Committed` only after confirmed commit, or `AlreadyCommitted` for a verified duplicate. Release owned resources before attempting delivery. A transport failure after commit leaves durable work. |
| `StageAsync` with a SQL transaction or MongoDB session | The application opens a transaction first. Reserve on that transaction before invoking its business callback. Stage the messages on the same transaction. | Return `Staged`. The caller commits, rolls back and disposes. Workers discover committed records by polling. Never send from this call or depend on a post-commit notification. |
| `StageAsync` with a relational `DbContext` | The EF adapter obtains the current transaction and forwards it to the SQL path. | Reject a missing transaction. Run application changes and `SaveChangesAsync` inside the reserved callback. Keep the context and transaction caller-owned. |

The caller-owned path must propagate reservation conflicts and all staging failures. Require rollback of that transaction, then check committed status outside it. This handles databases where a conflict invalidates the transaction and avoids committing unrelated caller writes on a duplicate. Expose a read-only operation lookup for lost commit responses. If the outcome remains uncertain, return an explicit indeterminate failure and retry under the same key. Never replay the business callback on the assumption that a timeout means rollback.

### Identity, snapshots and retention

Require a stable operation key and request fingerprint supplied by the application, such as an order submission ID and digest of the immutable request. Scope the key to [the existing consumer identity](../src/Late4dTrain.Route66.Core/Messaging/DeliveryIdentity.cs). Use an unambiguous, versioned encoding and a separate producer namespace. A different fingerprint for an existing committed key is a conflict. Store no raw request or idempotency key in logs.

Keep a provider-owned operation ledger with a unique owner/key pair, fingerprint, generation and links to its immediate batch and scheduled children. Reserve it atomically before user code. Record generated IDs once, preserve correlation and causation, and return the original handles on a verified duplicate. Use generation-specific child IDs so stale cancellation handles cannot affect a later operation after retention. Keep the ledger while any child is pending or quarantined. Start the deduplication retention window only when all children are terminal. Apply the same retention rule to handler receipts with scheduled children, including handlers that send nothing immediately. Document that business uniqueness constraints remain necessary beyond that window.

Require `CreatedAt` in every outbox snapshot. Track optional event occurrence time, due time and last attempt separately. Defer malformed batches without publishing them. Keep an unknown occurrence time distinguishable for [Phase 4](production-readiness-04-event-architecture.md).

### Durable scheduling

Offer explicit `ScheduleSendAsync` and `SchedulePublishAsync` on the transaction writer, also available through a scoped scheduling service inside enrolled ordinary handlers. Keep transport schedule IDs separate from durable handles. Validate the registered operation and snapshot at call time. Persist each scheduled message as a separate single-message outbox record in the same transaction, including owner, parent identity, stable message ID, immutable UTC due time and a mutable next-available time. Preserve immediate messages in their existing ordered batch. A future delivery must never block an immediate message behind it.

Use the store clock to claim due work and round upward to the provider's time precision. Reject negative delays and overflow. A past due time becomes eligible upon commit. The worker invokes ordinary send or publish once eligible, including for Direct. Polling and outages can delay delivery. Do not convert this into a second broker schedule. Allow cancellation by owner and handle through an atomic transition only while pending, unleased and before the original due time. A cancellation staged inside a transaction takes effect on commit. Return false when that condition fails. A failed dispatch cannot become cancellable again merely because its retry time moves forward.

## Implementation checklist

### 1. Establish the public contract and registration

- [x] Add failing tests for producer-only registration, transaction ownership, duplicate results, cancellation, invalid routes and delayed work. Preserve existing [handler tests](../src/Late4dTrain.Route66.Outbox.Tests/HandlerOutboxTests.cs).
- [x] Use a single `IOutboxTransaction` for immediate payloads, operation records, schedules and cancellation. Keep producer lookup and caller-owned staging as separate store capabilities. Expose provider-neutral writer and result types. Reject an unsupported capability before invoking user code. Specify `ArgumentException` for blank operation keys and `InvalidOperationException` for an inactive transaction. Give conflicting requests and uncertain commits distinct public exception types.
- [x] Add opt-in producer and producer-only modes to [outbox options](../src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/Route66OutboxOptions.cs). Factor a store-only registration path out of [HandlerStoreOptions](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/HandlerStoreOptions.cs). Keep one store, dispatcher and worker. Reject producer-only mode combined with handler filters. Preserve the default behaviour of existing registrations.

### 2. Implement transactions and schedules

- [x] Reuse [DeliveryReservation](../src/Late4dTrain.Route66.Core/Execution/DeliveryReservation.cs) to detect self-waits. Reject a nested producer transaction inside an active handler or producer callback. Bind capture to the selected router, close the writer on exit, reject late calls and check cancellation before callbacks and commit. Keep queries outside capture.
- [x] Implement deterministic ledger, scheduling, cancellation and lease races in [InMemoryOutboxStore](../src/Late4dTrain.Route66.Outbox/InMemoryOutboxStore.cs) using its clock. Document the lack of durable storage and database enlistment.
- [x] Implement the initial tables, due indexes and conditional state changes for [PostgreSQL](../src/Late4dTrain.Route66.Outbox.PostgreSql/PostgreSqlOutboxStore.cs) and [SQL Server](../src/Late4dTrain.Route66.Outbox.SqlServer/SqlServerOutboxStore.cs). Extract borrowed-transaction command helpers in [ReceiptDatabase](../src/Shared/Relational/ReceiptDatabase.cs). Validate the open connection, transaction and configured database before staging. Preserve provider-owned reservation locks and affected-row checks. Avoid a second connection during staging.
- [x] Extend [MongoDB](../src/Late4dTrain.Route66.Outbox.MongoDb/MongoDbOutboxStore.cs) with transactional ledger and child inserts. Require an active session on the configured client for borrowed work. Retain majority confirmation and exact reservation checks for owned commits. Never retry a borrowed commit. Create indexes outside user transactions.
- [x] Connect children to the existing dispatcher and [worker](../src/Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/OutboxWorker.cs). Guard completion, cancellation and ledger cleanup against concurrent claims and generation reuse. Make terminal accounting idempotent and recoverable after worker interruption. Record committed, duplicate, conflict and indeterminate counts and schedule lateness with bounded labels. Never attach request keys, fingerprints, payloads or database credentials to telemetry.

### 3. Integrate EF Core and package the feature

- [x] Add an optional `Late4dTrain.Route66.Outbox.EntityFrameworkCore` adapter with its own `outbox-efcore` release component. Use `net10.0` for this new project and validate EF Core Relational compatibility by restoring and compiling a public consumer. Preserve every existing target in [Directory.Build.props](../src/Directory.Build.props). Reference the public Outbox staging API. Keep EF packages and database drivers out of Core and base Outbox.
- [x] Exercise retries of the entire database transaction with a fresh context and stable operation key. Include an explicit EF example, an API submission, a recurring job with a distinct key per occurrence and a handler scheduling example in the [outbox guide](../src/Late4dTrain.Route66.Outbox/README.md).
- [x] Update [the solution](../src/Route66.slnx), release metadata, [package diagram](../README.md#package-dependencies), [architecture tests](../.github/scripts/tests/test_architecture.py) and [package smoke tests](../.github/scripts/smoke_packages.py). Check the adapter's assembly and symbols at its declared target while retaining existing target checks. Compile Direct-only, each provider, EF with each relational provider, and combined feature consumers. Keep production friend access within one component.

## Acceptance criteria

| Scenario | Evidence required |
| --- | --- |
| Owned or borrowed rollback, invalid message, callback failure or cancellation before commit | A separate reader finds no business change, committed operation, schedule or pending batch. The caller can retry. Borrowed resources remain caller-owned. |
| Two clients race or the commit reply is lost | One committed business change and one set of child IDs. Verified duplicates skip the callback. A mismatched fingerprint fails. An unknown outcome cannot produce an unconditional success. |
| Worker stops before send or after confirmation but before checkpoint | A second replica recovers the original IDs. A duplicate delivery causes one business effect with durable consumer deduplication enabled. |
| One future event, one immediate command and competing cancellation | Immediate command progresses independently. No early event. A committed winning cancellation prevents delivery. A rolled-back cancellation leaves the schedule eligible. |
| Expired lease, stale worker, retention shorter than schedule delay | Stale updates fail, the pending operation remains protected and another owner cannot claim or cancel it. |
| Consumers and stores | Repeat setup preserves pending batches and schedules. Incomplete records cannot trigger delivery. Router schedules retain their behaviour. Producer-only registration adds no handler policy. Core-only and Direct consumers acquire no EF or storage dependencies. |

## Verification

Run from the repository root after implementation. Use xUnit theories, AutoFixture, BDDfy Given/When/Then/And fixtures and Shouldly with exact exception types. Use a fake clock and controlled commit barriers for ordinary tests.

```powershell
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark external cases with `[Trait("Category", "Integration")]`. Use [isolated provider fixtures](../src/Late4dTrain.Route66.Outbox.Tests/README.md) for both SQL engines and a transactional MongoDB deployment. Exercise actual restarts and broker confirmation gaps. Run `dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory test-results` and verify every enabled suite executed in fresh results. Record skips, failures and environment limits.

## Local verification record

Implementation and checks completed on 17 December 2026 against the [Phase 1 merge](https://github.com/late4dtrain/route66/pull/47). See the [producer guide](../src/Late4dTrain.Route66.Outbox/README.md#producers-in-apis-and-jobs) for registration, transaction ownership, scheduling and provisioning examples.

| Area | Evidence |
| --- | --- |
| Build and regression | Release build with zero warnings and errors. All 1,013 non-integration tests passed. Formatting reported zero changes. |
| Full Release run | All 1,303 tests passed across eight assemblies, including 290 integration tests. No tests failed or skipped. The TRX verifier passed all 64 required checks for RabbitMQ 4.4, SQL Server 2022, PostgreSQL 17, MongoDB 7 replica set, Azurite and the local Service Bus simulator. No live Azure resources were used. |
| Ownership and recovery | [Producer tests](../src/Late4dTrain.Route66.Outbox.Tests/ProducerOutboxTests.cs) and [commit interruption tests](../src/Late4dTrain.Route66.Outbox.Tests/ProducerCommitTests.cs) cover reservations, duplicate IDs, cancellation, rollback and verification after disposal. The interrupted response is injected deterministically. Verification requires matching generation, fingerprint, message IDs and schedule handles. Unreadable snapshots and duplicate IDs fail before commit. |
| Persistent stores | [Relational tests](../src/Late4dTrain.Route66.Outbox.Tests/RelationalProducerTests.cs) verified initial setup and repeat setup on both engines, concurrent operations, borrowed transactions, rollback and child accounting. Both providers allowed a worker to claim a due message while a caller held open a transaction that failed to cancel it. [MongoDB tests](../src/Late4dTrain.Route66.Outbox.Tests/MongoDbOutboxTests.Producers.cs) verified session ownership, rollback, generation isolation and protection of incomplete receipts. [EF Core tests](../src/Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests/EntityFrameworkProducerTests.cs) retried a complete transaction with a fresh context on both SQL engines. |
| Saga persistence | [SQL Server identity tests](../src/Late4dTrain.Route66.Sagas.Tests/SqlServerSagaIdentityTests.cs) verified repeat setup, index safety and recovery after restart. The [store contracts](../src/Late4dTrain.Route66.Sagas.Tests/SagaStateStoreContractTests.cs) verified exact keys and receipt matching across all providers. [Recovery tests](../src/Late4dTrain.Route66.Sagas.Tests/SagaRecoveryPrefixTests.cs) verified that a Direct message ID equal to a broker cache key still advances its own step. [MongoDB lookup tests](../src/Late4dTrain.Route66.Sagas.Tests/MongoDbSagaStoreIndexTests.cs) verified that malformed BSON does not block a valid pending batch. |
| Delivery and timing | [RabbitMQ replay](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqProducerBrokerTests.cs) used a real broker with a deliberately lost checkpoint, a replacement provider and shared in-memory state. Two copies carried the same ID and the consumer handled the order once. [Scheduling tests](../src/Late4dTrain.Route66.Outbox.Tests/DurableScheduleTests.cs) verified deadlines, retained receipts, owner isolation, stale leases and lateness. |
| Packaging | 41 Python tests passed. Smoke verification checked 26 MIT-licensed packages, 18 component versions and 18 consumer builds. The new EF Core 10 adapter targets .NET 10. Existing library targets remain .NET Standard 2.1. |

Earlier Windows runs reproduced a pooled PostgreSQL connection read failure across test cases. Each relational outbox scenario now owns a separate pool shared by its replicas. Four consecutive focused runs and the full suite passed after isolation. Application pooling settings are unchanged.

**Provisioning.** [Create the initial storage](../src/Late4dTrain.Route66.Outbox/README.md#provision-an-outbox) before using a caller-owned transaction. All replicas use the same schema. Earlier development layouts require separate storage.

## Rollout, rollback and risks

1. Provision and validate tables and indexes. Repeat setup with pending batches and schedules. Verify that all replicas agree on sources, contract names and store ownership.
2. Enable one producer at a time. Reconcile business rows with committed operations, oldest overdue schedule and outstanding batches. Test the manual drain path in hosts without background workers.
3. To stop staging, keep workers servicing committed records and preserve the ledger. Drain, cancel or reconcile future schedules before retiring the workers.

Long-running callbacks retain database locks. Bound transaction size and document provider payload limits. Decide the supported EF major versions from the consumer build matrix. [Phase 3](production-readiness-03-recoverability.md) will own durable consumer retries, quarantine and saga deadlines. Preserve origin, due time, lease and cursor information for that work. A saga deadline must commit with saga state independently of this outbox.
