# Ordinary handler outbox tests

Run `dotnet test src/Late4dTrain.Route66.Outbox.Tests` from the repository root. Database tests skip when their environment setting is absent. Supply settings privately to the test process and use isolated databases.

| Tests | Coverage |
|---|---|
| [Handler behavior](HandlerOutboxTests.cs) | Direct and brokered delivery, context and router calls, ordering, rollback, retries, cancellation, duplicate detection and saga coexistence |
| [In-memory contracts](InMemoryOutboxStoreTests.cs) | Concurrent reservation, rollback, lease expiry, stale workers, retention and owner isolation |
| [Registration and worker](OutboxRegistrationTests.cs) | Settings, failed batches, cancellation after commit, startup recovery and application isolation |
| [SQL Server and PostgreSQL](RelationalOutboxTests.cs) | Commit visibility through a separate connection, rollback of business data and messages, recovery by a second provider, lease ownership and cleanup |
| [MongoDB](MongoDbOutboxTests.cs) | Transaction rollback, duplicate business keys, restart after a failed publish, leases and retention |

Set `ROUTE66_SQLSERVER_CONNECTION_STRING` or `ROUTE66_POSTGRESQL_CONNECTION_STRING` for a dedicated test database. The tests create a shared `route66_outbox` table and temporary order tables. They remove their business tables and receipts. The outbox schema remains.

Set `ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING` to opt into the [MongoDB provider](../Late4dTrain.Route66.Outbox.MongoDb/README.md) tests. The deployment must support transactions. The tests use one client and create and drop uniquely named databases. The existing saga-only MongoDB setting does not enable these tests.

The [integration workflow](../../.github/workflows/integration-tests.yml) starts a single-member MongoDB replica set for these tests. The [outbox guide](../Late4dTrain.Route66.Outbox/README.md) describes the guarantees each provider must preserve.
