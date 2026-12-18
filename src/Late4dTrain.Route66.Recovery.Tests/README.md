# Recovery tests

The [endpoint paging fixture](EndpointPageFixture.cs) seeds 4,096 quarantined rows from a different endpoint, requests one entry at a time, changes the index and restarts the dispatcher. It counts physical reads and documents loaded. Disposable test database accounts need permission to inspect the actual PostgreSQL query plan, SQL Server statistics XML and MongoDB execution statistics. A missing scope index or an owner-wide scan fails the test.

Run `dotnet test src/Late4dTrain.Route66.Recovery.Tests --configuration Release`. [Handoff tests](HandoffTests.cs) exercise interrupted writes, cancellation, invalid records, endpoint replacement, lease expiry and retry bounds. [Store tests](RecoveryStoreTests.cs) repeat the same restart, two-replica, quarantine, audit, resume and expiry assertions against memory and each enabled database.

[Receipt tests](ReplayReceiptTests.cs) let the worker lease expire after an effect commits. The next claim must run duplicate recovery without repeating the effect for both inbox and outbox receipts. [MongoDB index tests](MongoRecoveryShapeTests.cs) check that inconsistent owner or key fields and malformed arrays cannot hide a valid entry or allow the wrong claim or purge.

Use disposable stores and set `ROUTE66_POSTGRESQL_CONNECTION_STRING`, `ROUTE66_SQLSERVER_CONNECTION_STRING` and `ROUTE66_MONGODB_CONNECTION_STRING` privately. The suites create tables or collections if necessary. They use independent application identities. The [RabbitMQ](../Late4dTrain.Route66.RabbitMq.Tests/README.md) and [Service Bus](../Late4dTrain.Route66.AzureServiceBus.Tests/README.md) projects cover manual dead-letter import and settlement independently.
