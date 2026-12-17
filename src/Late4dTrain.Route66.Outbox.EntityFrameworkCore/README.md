# Producer outbox with EF Core

Use `IProducerOutbox.StageAsync(db, …)` when an API or job owns an EF Core transaction. The adapter passes the context's current relational transaction to the [outbox](../Late4dTrain.Route66.Outbox/README.md). Application writes, the operation record, outgoing messages and schedules become visible together when the application commits.

The adapter targets .NET 10 and references EF Core Relational 10 and the Route66 Outbox runtime. Install the adapter and the matching pair of providers.

| Database | Route66 package | EF Core package |
| --- | --- | --- |
| SQL Server | `Late4dTrain.Route66.Outbox.SqlServer` | `Microsoft.EntityFrameworkCore.SqlServer` |
| PostgreSQL | `Late4dTrain.Route66.Outbox.PostgreSql` | `Npgsql.EntityFrameworkCore.PostgreSQL` |

## Configure the application

This example uses SQL Server. The application supplies `OrdersDb`, its entity and event types, a route for each event and the database setting from private configuration.

```csharp
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Outbox.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

services.AddDbContextFactory<OrdersDb>(db =>
    db.UseSqlServer(connection, sql => sql.EnableRetryOnFailure()));

services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:orders:api");
    // Register the application's OrderPlaced and PaymentReminder routes here.
    routes.UseOutbox(options =>
    {
        options.ProducerOnly = true;
        options.UseSqlServerStore(connection);
    });
});
```

Provision the outbox before starting an application transaction. Use the provider's schema script or call `IOutboxStore.InitializeAsync(token)` during deployment. Staging uses the caller's existing connection. A custom connection factory requires initialisation before staging. Use the same database and stable source on every replica.

## Retry the entire operation

Supply an operation key and fingerprint derived from the request. Keep both stable across attempts. Start a fresh context and transaction for every execution strategy attempt. Add business changes and call `SaveChangesAsync` inside the callback so the reservation happens first.

```csharp
static async Task SubmitAsync(IDbContextFactory<OrdersDb> factory, IProducerOutbox producer,
    Guid orderId, string key, string fingerprint, CancellationToken token)
{
    await using var bootstrap = await factory.CreateDbContextAsync(token);
    var strategy = bootstrap.Database.CreateExecutionStrategy();
    try
    {
        await strategy.ExecuteAsync(async ct =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await producer.StageAsync(db, key, fingerprint, async (writer, inner) =>
            {
                db.Orders.Add(new Order { Id = orderId });
                await db.SaveChangesAsync(inner);
                await writer.PublishAsync(new OrderPlaced(orderId), inner);
                await writer.SchedulePublishAsync(new PaymentReminder(orderId), TimeSpan.FromDays(1), inner);
            }, ct);
            await transaction.CommitAsync(ct);
        }, token);
    }
    catch (ProducerConflictException)
    {
        // The failed attempt's transaction has been disposed. Verify the original commit.
        if (await producer.FindAsync(key, fingerprint, token) is null)
            throw;
    }
}
```

The context must have an active relational transaction. Missing transactions fail before the callback. A successful stage returns `ProducerStatus.Staged`. Route66 leaves commit, rollback and disposal to the caller. On failure, roll back or dispose the transaction before looking up the operation. A conflicting fingerprint raises `ProducerConflictException`. If a commit acknowledgement is lost, look up the same key and fingerprint outside the transaction. An absent result alone cannot prove rollback. Preserve the key for reconciliation and retries.

The hosted worker discovers committed messages by polling. Without a running host, call `OutboxDispatcher.DrainAsync` repeatedly from a worker. Consumers should tolerate redelivery. Keep HTTP calls and writes through other connections outside the retryable callback.
