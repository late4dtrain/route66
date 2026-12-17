# Transactional inbox tests

[Nested PostgreSQL deliveries](PostgreSqlNestedDeliveryTests.cs) exercise shared receipt tables and separate session-local tables, rollback and retry. The PostgreSQL role needs permission to create temporary tables. [MongoDB reservations](MongoDbInboxTests.cs) also exercise reentry across both features. [SQL Server initialization](SqlServerReceiptTests.cs) checks all combinations of missing and retained Outbox indexes while preserving pending and completed receipts.

[Independent handler tests](IndependentHandlerReceiptTests.cs) cover subscriber and decorator removal, unreadable duplicates, fresh deliveries and command factories with both receipt policies.

Run [delivery boundary tests](DeliveryBoundaryTests.cs) for nested Direct reentry, cancellation at reservation and deserialization, and saga cancellation. [Store registration](CustomStoreRegistrationTests.cs) and [reservation domains](ReservationDomainTests.cs) require no infrastructure. The [SQL Server](SqlServerReceiptTests.cs) and [PostgreSQL](PostgreSqlReceiptTests.cs) suites share a [contract fixture](Fixtures/RelationalReceiptFixture.cs) covering initialization, rollback, lookup, lease progress and bounded cleanup. The [serializer suite](PostgreSqlSerializerTests.cs) shares a single-connection pool between a serializer and each receipt store for both mixed events and decorated commands.

Use the .NET 10 SDK and run these commands from the repository root. The full project includes database tests that skip when the corresponding environment variable is absent or blank.

```sh
dotnet test src/Late4dTrain.Route66.Inbox.Tests
```

To exercise the in-memory and registration behavior without contacting a database, even if database settings are present, run the filtered suite.

```sh
dotnet test src/Late4dTrain.Route66.Inbox.Tests --filter "Category!=Integration"
```

## Coverage

| Suite | Behavior under test |
|---|---|
| [Handler delivery](HandlerInboxTests.cs) | Direct calls and broker envelopes, contract selection, producer and application identity, stale cache entries, event fan-out, query bypass, concurrent replicas, cancellation, retries and manual cleanup |
| [Mixed events and decorated saga commands](MixedSubscriberReceiptTests.cs) | Direct and broker redelivery with an inbox or outbox receipt. Covers subscriber order, active and terminal sagas, hidden adapters, unreadable bodies, cancellation during deserialization, repeated send failures, original message IDs and stale cache entries. |
| [Saga receipt recovery](SagaReceiptRecoveryTests.cs) | Recovery across provider restarts, custom stores, rejection of missing ownership or `InputReceipt`, protection from a repeated cancellation, registration order across decorated and plain adapters, ignored messages and normalized keys |
| [Saga-only broker cache](SagaOnlyCacheTests.cs) | Cache reads and writes for commands and events under global inbox and outbox policies, retry of pending sends and protection against restarting a terminal saga |
| [Changing subscribers](SagaSubscriberChangeTests.cs) | A cancellation receipt protects a replacement saga after removal of an event subscriber or a command decorator |
| [Named receipts](NamedEndpointReceiptTests.cs) | Two subscribers on two replicas, isolated and split transaction owners, cache hits and replay of a [Phase 3 delivery](Fixtures/Phase3Delivery.json) after explicit receipt reconciliation |
| [Ordered projections](Fixtures/OrderedProjectionFixture.cs) | Enlisted row locks on PostgreSQL and SQL Server, duplicate and stale updates, independent subscriptions, delayed predecessors and a persistent gap sent to quarantine |
| [Dual-role messages](DualRoleInboxTests.cs) | Publishing an unsubscribed event creates no command receipt even when the contract also implements `ICommand` |
| [Registration and worker](InboxRegistrationTests.cs) | Configuration, store ownership and disposal, disjoint inbox and outbox contracts, subscriber enumeration including empty and explicitly supplied collections, cleanup limits and shutdown |
| [SQL Server and PostgreSQL](RelationalInboxTests.cs) | Enlisted writes observed from a second connection, rollback after failure or cancellation, successful retry, duplicate suppression across providers, competing reservations, owner isolation and retention |
| [PostgreSQL serializer](PostgreSqlSerializerTests.cs) | A serializer and an inbox or outbox share a single-connection pool. A committed duplicate skips the serializer and both subscribers. |
| [MongoDB](MongoDbInboxTests.cs) | Session-based writes, rollback, retries, restarts, competing reservations, majority confirmation, cleanup racing an `_id` conflict and unrelated unique-index errors |

The handler tests process broker envelopes in memory. They need no live message broker. A key assertion across providers is that **an immediate send can remain visible after rollback**. Only the receipt and writes using the active session share the [inbox transaction](../Late4dTrain.Route66.Inbox/README.md#transaction-boundary-and-retries).

## Running against real stores

Supply the settings privately to the test process. Use dedicated test databases with permission to create and remove test data. Run the full command above or filter by the class name, for example `--filter FullyQualifiedName~MongoDbInboxTests`. Check the test summary for skipped cases before treating a provider as verified.

| Setting | Requirements and cleanup |
|---|---|
| `ROUTE66_SQLSERVER_CONNECTION_STRING` | SQL Server with access to `dbo` and transaction-owned application locks. The shared `dbo.route66_inbox` table and its index remain after the run. |
| `ROUTE66_POSTGRESQL_CONNECTION_STRING` | PostgreSQL with schema access to `public`. The shared `public.route66_inbox` table and its index remain after the run. |
| `ROUTE66_INBOX_MONGODB_CONNECTION_STRING` | A transaction-capable replica set or sharded cluster. The tests create and drop a uniquely named database for each case. The saga and outbox settings do not enable these tests. |

The [relational fixture](Fixtures/RelationalInboxFixture.cs) gives each case a unique application source. Tests that enlist order writes create a uniquely named business table and drop it on disposal. The tests purge their own completed receipts. A failed or interrupted run can leave data behind.

The [integration workflow](../../.github/workflows/integration-tests.yml) uses a single-member MongoDB replica set. The [MongoDB guide](../Late4dTrain.Route66.Inbox.MongoDb/README.md) explains the session and deployment requirements. The majority confirmation test simulates delayed visibility while using MongoDB's actual uniqueness constraint.
