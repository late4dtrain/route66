# Transactional outbox for ordinary handlers

For registration, hosted maintenance and the in-memory store, reference [the DI package](../Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md). See [installation options](../../README.md#installing) for project references and package feeds.

`Late4dTrain.Route66.Outbox` lets a command or event handler save application data and outgoing commands and events in one local transaction. The receiver can finish a committed delivery when the broker is unavailable. A worker retries the saved messages after a restart. Dispatch is **at least once**.

For durable storage, choose the [SQL Server](../Late4dTrain.Route66.Outbox.SqlServer/README.md), [PostgreSQL](../Late4dTrain.Route66.Outbox.PostgreSql/README.md) or [MongoDB](../Late4dTrain.Route66.Outbox.MongoDb/README.md) provider. The in-memory store is for tests.

The outbox includes its own duplicate receipt. Choose the [standalone inbox](../Late4dTrain.Route66.Inbox/README.md) when a handler needs transactional duplicate detection with immediate sends. To use both in one application, give each a disjoint `For<T>()` selection. Each store has its own receipt history. Before switching a contract, drain any pending outbox work and account for older messages that may run again.

## PostgreSQL example

Reference `Late4dTrain.Route66.Outbox.PostgreSql` to include the driver and registration methods.

Also reference `Microsoft.Extensions.Hosting` and the [Direct DI package](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md). The example uses the .NET Generic Host with implicit usings. Supply `ConnectionStrings__Orders` privately and create an application table with `CREATE TABLE orders (id uuid PRIMARY KEY)`.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Configure the Orders database.");

builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseDirect(direct =>
    {
        direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>();
        direct.Receive<OrderPlaced>().WithHandler<NotifyKitchen>();
    });
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UsePostgreSqlStore(() => new NpgsqlConnection(connection)).EnsureCreated();
    });
});

using var host = builder.Build();
await host.StartAsync();
await host.Services.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(Guid.NewGuid()));
await host.StopAsync();

public sealed record PlaceOrder(Guid Id) : ICommand;
public sealed record OrderPlaced(Guid Id) : IEvent;

public sealed class PlaceOrderHandler(IOutboxSession session) : ICommandHandler<PlaceOrder>
{
    public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        await using var insert = session.Connection.CreateCommand();
        insert.Transaction = session.Transaction;
        insert.CommandText = "INSERT INTO orders (id) VALUES (@id)";
        var id = insert.CreateParameter();
        id.ParameterName = "@id";
        id.Value = context.Message.Id;
        insert.Parameters.Add(id);
        await insert.ExecuteNonQueryAsync(token);

        await context.PublishAsync(new OrderPlaced(context.Message.Id), token);
    }
}

public sealed class NotifyKitchen : IEventHandler<OrderPlaced>
{
    public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken token)
    {
        Console.WriteLine($"Committed order {context.Message.Id}, event {context.MessageId}");
        return Task.CompletedTask;
    }
}
```

For **SQL Server**, reference `Late4dTrain.Route66.Outbox.SqlServer`, use `uniqueidentifier` for the order ID and remove the `Npgsql` import. Set the store registration to `outbox.UseSqlServerStore(() => new Microsoft.Data.SqlClient.SqlConnection(connection)).EnsureCreated()`. The same handler works. Each factory call must return a fresh connection. Route66 opens it and owns both the transaction and connection.

To send to a broker, replace the outgoing Direct event route with a [Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md) or [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md) publish route. Leave the handler and its database code unchanged. The incoming message can also arrive from either broker.

## Transaction boundary

1. `For<T>()` selects the **incoming** handler contract. Repeat it for more types. Omitting it covers all ordinary commands and events. Register `UseOutbox` once for a service collection and select one store.
2. Route66 reserves a receipt for this application and incoming delivery. A committed receipt skips the ordinary handlers on redelivery. Set a stable `Source` shared by replicas and distinct across applications. Broker receipts use the producer source and message ID. Direct uses the message ID. A new Direct send normally creates a new ID.
3. Inject `IOutboxSession` into a scoped or transient handler and read its properties inside `HandleAsync`. Assign the supplied transaction to **every** database command. Independently opened connections, external APIs, files and other databases are outside this transaction. Never commit or dispose the session yourself.
4. Await `SendAsync` and `PublishAsync` through the context or an injected Route66 router. Each call validates its route and takes a JSON snapshot with its own ID, correlation and causation. It completes when buffered. The handler must await all its work. Queries, scheduling and cancellation of scheduled messages happen immediately.
5. Before commit, a handler error, serialization error or cancellation rolls back the reservation and enlisted writes. A [handler retry](../../README.md#handler-retries-and-recoverability) starts with a fresh transaction and empty buffer. Event subscribers run in registration order. An exception in a later subscriber rolls back all ordinary subscribers' enlisted writes.
6. Route66 commits the receipt and ordered batch with the application writes, releases the transaction and attempts delivery. A post-commit delivery failure leaves pending work. It does not undo the order or retry the original handler. A Direct recipient therefore runs after the parent commit and may run later during recovery.

**Background work.** Route66 closes the batch when the handler group returns. A child task that inherited the capture and tries to send or publish through the same router after that point gets `InvalidOperationException`. A separate worker using the original message context can [continue the conversation](../../README.md#correlation-and-causation), but its send is outside the original transaction and can succeed even if the handler rolled back.

### Events shared with sagas

When a redelivery finds a committed receipt, the dispatcher checks for any ordinary batch due for dispatch. Route66 skips subscriber callbacks and saga lifecycle steps. It checks for pending saga sends from the original delivery in saga registration order, including when decorators wrap the adapters. Recovery uses the saved delivery identity and leaves a replacement saga at the same key untouched.

An outbox event shared by ordinary subscribers and sagas bypasses [handled-message cache](../../README.md#messages-delivered-more-than-once) reads and writes. A message handled exclusively by saga adapters keeps the configured cache and creates no ordinary receipt. A cache hit can still retry saved saga sends. Ordinary outbox contracts without sagas retain their usual broker cache behavior.

The saga runner suspends the ordinary outbox while it runs a command or event, even when a decorator calls the adapter. The decorator's sends before and after the call remain in the surrounding ordinary batch. A rollback can discard those sends while the saga's saved messages remain available for delivery. If a committed receipt skips the decorator on redelivery, [saga recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) can retry saved messages without invoking the decorator again.

If you remove the last ordinary subscriber or decorator, built-in outbox stores still check for a committed receipt before running independent handlers on a cache miss or when no cache is configured. This check also applies when there is no registered recovery participant. Both pending and completed receipts count. A matching receipt allows dispatch of a due ordinary batch and recovery of saved saga sends. Custom stores can implement [`IOutboxReceiptLookup`](../Late4dTrain.Route66.Outbox/IOutboxStore.cs) to support this check.

## Recovery and duplicates

Dispatching a command or event outside the `For<T>()` selection does not resolve the outbox store. The hosted worker resolves the store independently to recover previously committed work.

`UseOutbox` registers a hosted worker. Keep the host running for automatic sweeps. A manually built provider can call `await provider.GetRequiredService<OutboxDispatcher>().DrainAsync(token)` repeatedly. It returns the number of batches claimed, including deferred failures. The worker also removes expired **completed** receipts. Pending batches remain until delivered. No handler instance, open transaction or in-memory timer is required to resume pending work in a durable store.

Replicas use leases and conditional updates. Each confirmed message advances the saved cursor. A later failure leaves the successful prefix alone. A crash between a successful send and its progress write can repeat that send. A lease that expires while delivery is still running can also produce a duplicate. Choose a lease long enough for the entire batch, including Direct handler retries. Every replay uses the original outgoing IDs. Make consumers idempotent. Ordering applies within a batch only.

Use equivalent routes, type names and serializer settings on every replica. The outbox stores the mapped contract name and operation and only resolves registered outgoing routes. Keep those names stable with `[MessageType]`. Pending work follows the current route. Drain before removing or changing routes or changing `Source`. A broken route or unreadable payload remains pending and is deferred, letting other batches proceed.

## Settings and provisioning

Pass `configuration.GetSection("Route66")` to `AddRoute66` and call `UseOutbox` in code. The callback chooses the store, filters and any overrides. A section alone does not enable the outbox.

```json
{
  "Route66": {
    "Outbox": {
      "Store": { "EnsureCreated": false },
      "PollInterval": "00:00:10",
      "RetryDelay": "00:00:30",
      "LeaseDuration": "00:02:00",
      "Retention": "7.00:00:00",
      "BatchSize": 100
    }
  }
}
```

| Option | Meaning |
|---|---|
| `Store:EnsureCreated` | Create the store on first use or sweep. Application tables are always your responsibility. |
| `PollInterval` | Time between worker sweeps. |
| `RetryDelay` | Minimum delay before another attempt after a dispatch failure. Independent of the handler retry policy. |
| `LeaseDuration` | Time before another dispatcher can recover an abandoned batch. |
| `Retention` | Minimum time to retain a completed receipt for duplicate detection. After removal the same ID can run again. |
| `BatchSize` | Positive maximum number of batches claimed and completed receipts purged per sweep. |
| `SerializerOptions` | Code-only `JsonSerializerOptions` for snapshots. Register converters for types that need them, including polymorphic contracts. Verify round trips before deployment. |

Durations must be at least one millisecond. The poll interval must also fit a .NET timer. For production provisioning, run `await provider.GetRequiredService<IOutboxStore>().InitializeAsync(token)` with schema permissions ahead of the application, then keep `EnsureCreated` off. The SQL providers use `dbo.route66_outbox` or `public.route66_outbox`. The [PostgreSQL definitions](../Late4dTrain.Route66.Outbox.PostgreSql/PostgreSqlOutboxStore.cs) and [SQL Server definitions](../Late4dTrain.Route66.Outbox.SqlServer/SqlServerOutboxStore.cs) include the primary key and pending and completed indexes. Run against SQL Server 2016 or later or PostgreSQL with `SKIP LOCKED` support. Use a dedicated database user with the required read and write access. Protect the stored JSON like business data.

## Monitoring and test stores

Check [outbox logs](../../README.md#log-events) for duplicates (6001), pending send failures (6002), store or sweep failures (6003), lost leases (6004), transaction cleanup errors (6005) and completed batches (6006). Investigate repeated failures before changing a pending record. Restore the missing route or service, then wait for the next sweep or call `DrainAsync`.

`UseInMemoryStore()` exercises buffering, leases and duplicate detection in a single process. It cannot enlist database writes and loses its contents at restart. Use `UseStore(...)` for a custom [transaction and store implementation](IOutboxStore.cs). The implementation must reserve and commit receipts atomically with its business transaction, fence stale workers and never remove pending batches during cleanup. See the [test guide](../Late4dTrain.Route66.Outbox.Tests/README.md).

| Registration | Who disposes the store? |
|---|---|
| `outbox.UseStore(store)` | The caller, after every provider sharing that instance has stopped. |
| `outbox.UseStore(provider => new MyOutboxStore(...))` | Each service provider disposes its own singleton when it shuts down. |

## Nested Direct deliveries

A nested call cannot reuse an active ancestor’s reservation. The guard checks the consumer, delivery key and storage resource before it opens a connection. Both features share this check. Keep their tables or collections separate because they have different storage contracts. Direct sends normally get a fresh ID.

For memory stores the resource is the store instance. For SQL it is the table or lock resource in the configured database. MongoDB uses the configured servers, database and collection. A connection factory can hide its target. Give independent databases distinct `ReservationDomain` values when they use the same resource names, and give aliases of one database the same value. See [nested deliveries](../../README.md#nested-deliveries-and-reservations). Wrappers should forward `IReservationDomain.ReservationDomain` and read-only lookup. If either store lacks a domain, the same consumer and delivery ID conflict with an active ancestor across both features.
