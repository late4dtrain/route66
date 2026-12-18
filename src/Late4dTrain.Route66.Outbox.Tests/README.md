# Producer and handler outbox tests

The [MongoDB contention suite](MongoDbOutboxConcurrencyTests.cs) uses a replica set to verify delayed majority reads, cleanup racing a replacement and unrelated uniqueness errors. The [Inbox test project](../Late4dTrain.Route66.Inbox.Tests/README.md) runs shared provider contracts, including cursor fencing, payloads longer than 4,000 characters and the PostgreSQL single-connection serializer cases.

Run `dotnet test src/Late4dTrain.Route66.Outbox.Tests` from the repository root. Database tests skip when their environment setting is absent. Supply settings privately to the test process and use isolated databases.

| Tests | Coverage |
|---|---|
| [Producer operations](ProducerOutboxTests.cs) and [commit verification](ProducerCommitTests.cs) | Duplicate and competing operations, lost commit responses, mismatched results, duplicate outgoing IDs, rollback, cancellation, identity reuse and bounded metrics |
| [Durable schedules](DurableScheduleTests.cs) | Handler-only schedules, owner isolation, lease expiry, late dispatch, retention and invalid routes |
| [Saved contracts](SavedContractTests.cs) and [provider fixture](Fixtures/SavedContractFixture.cs) | A [Phase 3 batch](Fixtures/Phase3Batch.json), producer message and schedule replay through operation-specific mappings on memory, SQL Server, PostgreSQL and MongoDB. Covers unknown times, retained metadata and quarantined conversions. |
| [Quarantine and resume](OutboxRecoveryTests.cs) | Failure count and age budgets, prevention of duplicate delivery, cursor checkpoints, snapshot conflicts, audited resume and stale operator actions |
| [Renewable leases](OutboxLeaseTests.cs) | Two workers, a slow Direct handler, lost renewal responses, cancellation, ignored deadlines and interrupted checkpoints under a controlled clock |
| [Shared recovery contract](Fixtures/OutboxRecoveryFixture.cs) | The same two-replica test on memory, PostgreSQL, SQL Server and MongoDB checks lease fencing, targeted claims, producer and child accounting, concurrent resume, expiry and paging past unreadable or mismatched records |
| [SQL producers](RelationalProducerTests.cs) and [EF Core retries](../Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests/README.md) | PostgreSQL and SQL Server transaction ownership, claims after rejected cancellation, repeat setup with pending work, and retries with a fresh context |
| [MongoDB producers](MongoDbOutboxTests.Producers.cs) | Caller session validation, staged writes, ledger retention, deadlines, cancellation and rejection of incomplete receipts |
| [Handler behavior](HandlerOutboxTests.cs) | Direct and brokered delivery, context and router calls, ordering, rollback, retries, cancellation, duplicate detection and saga coexistence |
| [Decorated saga handlers](DecoratedSagaOutboxTests.cs) | Command and event decorators, ordinary commit and rollback, independent saga delivery and recovery of pending sends with their original IDs |
| [In-memory contracts](InMemoryOutboxStoreTests.cs) | Concurrent reservation, rollback, lease expiry, stale workers, retention and owner isolation |
| [Registration and worker](OutboxRegistrationTests.cs) | Settings, malformed batches, snapshots missing `CreatedAt`, invalid scheduled batches, cancellation after commit, startup recovery and application isolation |
| [Contract selection](OutboxSelectionTests.cs) | Unselected commands and events still run when the outbox store factory fails |
| [Store ownership](OutboxStoreOwnershipTests.cs) | Caller-owned instances, provider-owned singletons and mutually exclusive store registrations |
| [SQL Server and PostgreSQL](RelationalOutboxTests.cs) | Commit visibility through a separate connection, rollback of business data and messages, recovery by a second provider, lease ownership and cleanup |
| [MongoDB](MongoDbOutboxTests.cs) | Transaction rollback, duplicate business keys, restart after a failed publish, leases and retention |

The inbox project exercises both receipt types in the [shared event](../Late4dTrain.Route66.Inbox.Tests/MixedSubscriberReceiptTests.cs), [saga recovery](../Late4dTrain.Route66.Inbox.Tests/SagaReceiptRecoveryTests.cs) and [saga-only cache](../Late4dTrain.Route66.Inbox.Tests/SagaOnlyCacheTests.cs) suites. Run these without a broker or database to check recovery order, replacement protection, decorators and cache hits.

```sh
dotnet test src/Late4dTrain.Route66.Inbox.Tests --filter "FullyQualifiedName~MixedSubscriberReceiptTests|FullyQualifiedName~SagaReceiptRecoveryTests|FullyQualifiedName~SagaOnlyCacheTests"
```

Set `ROUTE66_SQLSERVER_CONNECTION_STRING` or `ROUTE66_POSTGRESQL_CONNECTION_STRING` for a dedicated test database. The tests create a shared `route66_outbox` table and temporary order tables. They remove their business tables and receipts. The outbox schema remains.

Set `ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING` to opt into the [MongoDB provider](../Late4dTrain.Route66.Outbox.MongoDb/README.md) tests. The deployment must support transactions. The tests use one client and create and drop uniquely named databases. The saga and inbox settings do not enable these tests.

The [integration workflow](../../.github/workflows/integration-tests.yml) starts a single-member MongoDB replica set for these tests. The [outbox guide](../Late4dTrain.Route66.Outbox/README.md) describes the guarantees each provider must preserve.
