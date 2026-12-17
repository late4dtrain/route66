# EF Core producer outbox tests

[Component tests](EntityFrameworkOutboxTests.cs) verify rejection before the callback when no EF transaction is active. They use a connection factory that fails if contacted.

```sh
dotnet test src/Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests --configuration Release --filter "Category!=Integration"
```

For [integration tests](EntityFrameworkProducerTests.cs) provide `ROUTE66_SQLSERVER_CONNECTION_STRING` and/or `ROUTE66_POSTGRESQL_CONNECTION_STRING` privately for isolated test databases. The fixture provisions the outbox and creates `route66_ef_orders` if absent. It removes its test order on completion. Use a disposable database because schema objects and operation records remain.

```sh
dotnet test src/Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests --configuration Release
```

Each enabled provider runs an EF execution strategy with a controlled failure after the first `SaveChangesAsync` and stage. A new context retries the same key. An independent reader checks the committed order and message identities. A third transaction checks the duplicate reservation. Only the second attempt's schedule can be cancelled and its immediate event delivered.
