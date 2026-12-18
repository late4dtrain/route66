# Transactional inbox for command and event handlers

For registration, hosted maintenance and the in-memory store, reference [the DI package](../Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/README.md). See [installation options](../../README.md#installing) for project references and package feeds.

`Late4dTrain.Route66.Inbox` saves a receipt for an incoming message in the same database transaction as the handler's business writes. If a broker redelivers after a lost acknowledgement, Route66 finds the committed receipt and skips the ordinary handlers. The [SQL Server](../Late4dTrain.Route66.Inbox.SqlServer/README.md) and [PostgreSQL](../Late4dTrain.Route66.Inbox.PostgreSql/README.md) stores share receipts across application replicas and restarts. [MongoDB](../Late4dTrain.Route66.Inbox.MongoDb/README.md) is available separately.

**Outgoing messages are immediate.** A notification sent before a handler fails can reach its recipient even though the database changes roll back. Choose the [transactional outbox](../Late4dTrain.Route66.Outbox/README.md) for handlers that need to save outgoing commands or events with their writes and dispatch them after commit.

## PostgreSQL example

Reference `Late4dTrain.Route66.Inbox.PostgreSql` to include the driver and registration methods.

Use a .NET console application with implicit usings, `Microsoft.Extensions.Hosting` and the [Direct DI package](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md). Supply `ConnectionStrings__Orders` privately through the host configuration. Create the business table once with `CREATE TABLE orders (id uuid PRIMARY KEY)`.

The example delivers the same command twice with the same message ID. Both sends complete and the handler inserts one row. A fresh ID on each program run lets you repeat the example.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Messaging;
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
    routes.UseDirect(direct => direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>());
    routes.UseInbox(inbox =>
    {
        inbox.For<PlaceOrder>();
        inbox.UsePostgreSqlStore(() => new NpgsqlConnection(connection)).EnsureCreated();
    });
});

using var host = builder.Build();
await host.StartAsync();
try
{
    var router = host.Services.GetRequiredService<ICommandRouter>();
    var order = new PlaceOrder(Guid.NewGuid());
    var id = Guid.NewGuid().ToString("N");
    var metadata = new MessageMetadata(id, id, null);
    for (var delivery = 0; delivery < 2; delivery++)
    {
        using var scope = MessageScope.BeginSendingAs(metadata);
        await router.SendAsync(order);
    }
}
finally
{
    await host.StopAsync();
}

public sealed record PlaceOrder(Guid Id) : ICommand;

public sealed class PlaceOrderHandler(IInboxSession inbox) : ICommandHandler<PlaceOrder>
{
    public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        await using var insert = inbox.Connection.CreateCommand();
        insert.Transaction = inbox.Transaction;
        insert.CommandText = "INSERT INTO orders (id) VALUES (@id)";
        var id = insert.CreateParameter();
        id.ParameterName = "@id";
        id.Value = context.Message.Id;
        insert.Parameters.Add(id);
        await insert.ExecuteNonQueryAsync(token);
    }
}
```

For **SQL Server**, reference `Late4dTrain.Route66.Inbox.SqlServer`, use `uniqueidentifier` for the order ID and remove the `Npgsql` import. Set the store registration to `inbox.UseSqlServerStore(() => new Microsoft.Data.SqlClient.SqlConnection(connection)).EnsureCreated()`. Each factory call must return a fresh connection. Route66 opens it and owns its transaction and disposal.

For [Azure Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md) or [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md), configure a receive route for `PlaceOrder` and keep the host running. The receiver obtains the delivery identity from the envelope. `BeginSendingAs` above simulates a redelivery over Direct.

## Selecting handlers and identifying duplicates

- Register `UseInbox` once per service collection with exactly one store. Repeat `For<T>()` to select incoming contracts. Omitting the filter selects all commands and events. Queries, unsubscribed events and messages handled only by saga adapters create no ordinary receipt.
- Set a stable `Source` for the receiving application. Replicas must share this value and the same store. Give independent applications different values. Changing the source makes existing receipts ineligible for duplicate detection and cleanup by the new application.
- Broker identities combine the producer's source and message ID. A named receiver adds its stable endpoint name. Direct identities use the message ID in a separate namespace. Ordinary Direct sends generate fresh IDs. The contract, correlation ID and business key do not distinguish two receipts. Give different messages unique IDs across contracts and retain business constraints for operations that can arrive under different IDs.
- Broker deliveries that use an inbox receipt bypass `RememberHandledMessages` reads and writes. This includes events shared by ordinary handlers and sagas. A message handled exclusively by saga adapters keeps the configured broker cache. A cache hit can still recover pending saga sends.

### Isolate event subscribers

Declare one physical queue or subscription for each independent copy. In the same `AddRoute66` configuration, assign each group an explicit transaction owner. This example assumes a stable `Source`, named broker routes for `OrderPlaced` and the PostgreSQL provider packages.

```csharp
routes.UseInbox(inbox =>
{
    inbox.For<OrderPlaced>("order-board");
    inbox.UsePostgreSqlStore(database);
});
routes.UseOutbox(outbox =>
{
    outbox.ForEndpoint("notifications");
    outbox.UsePostgreSqlStore(database);
});
```

`For<T>("order-board")` selects one event at that endpoint. `ForEndpoint("notifications")` selects every event on that receiver. An unqualified `For<T>()` applies to that type across receivers, including Direct. Keep all selections disjoint. Each receiver reserves its own receipt under the application's existing store owner. Retries and cache hits on one endpoint leave the other endpoint independent.

When changing an unnamed receiver to a named one, stop old readers and reconcile pending work before starting the replacement. For each verified effect, compare `DeliveryIdentity.ForBroker(source, id).StorageKey` with `DeliveryIdentity.ForBroker(source, id, endpoint).StorageKey` using the original producer source and ID. A global receipt alone cannot prove that either new subscriber performed its business effect. A pending retry retains the original recovery ID and binding. Reuse them only for the corresponding group. See the [cutover tests](../Late4dTrain.Route66.Inbox.Tests/NamedEndpointReceiptTests.cs).

### Apply versions in order

Use the event's stable stream key and positive sequence. In the handler's `IInboxSession` transaction, lock the projection row for that stream and read the last applied version. Use `SELECT ... FOR UPDATE` on PostgreSQL or `WITH (UPDLOCK)` on SQL Server. With the row locked, call `EventOrder.Check(current, incoming)` from `Late4dTrain.Route66.Messaging`.

- On `true`, apply the change and advance the version in the same transaction.
- On `false`, count the stale update and return without changing the projection. The ordinary receipt can still commit.
- A gap raises `DeferDeliveryException` with reason `sequence_gap`. Let it escape so the transaction rolls back. Configure [durable recovery](../Late4dTrain.Route66.Recovery/README.md) on this receiver. Other streams can progress while the missing predecessor arrives. Investigate a quarantined gap before resuming.

The [relational fixture](../Late4dTrain.Route66.Inbox.Tests/Fixtures/OrderedProjectionFixture.cs) exercises both lock strategies with two replicas and two subscribers. If streams share a table, include the projection identity in its key.

## Transaction boundary and retries

1. Route66 reserves the incoming identity before calling `HandleAsync`. An unavailable inbox fails the attempt. A concurrent delivery can proceed after rollback. Only a committed receipt proves that the work finished.
2. Inject the scoped `IInboxSession` into a scoped or transient handler. Access its properties inside `HandleAsync` and assign the transaction to every participating database command. Await all work before returning. Leave commit, rollback and disposal to Route66.
3. Successful completion commits the receipt and enlisted writes together. A handler exception or cancellation observed before commit releases the reservation and rolls back the writes. Each [local retry](../../README.md#handler-retries-and-recoverability) gets a fresh scope and transaction. A broker can also redeliver the same ID.

Route66 resolves the event's subscribers in the attempt scope **before** opening the inbox transaction. This includes late registrations and applicable open generic handlers. Constructors can run on a duplicate, so keep side effects and session access in `HandleAsync`. An empty subscriber list or a list containing only `IIndependentHandler` implementations creates no inbox receipt.

Even if the same type implements both `ICommand` and `IEvent`, Direct publish checks the event subscribers before opening a transaction. When only independent handlers remain, even without a recovery participant, the built-in stores can [look up a receipt committed by ordinary subscribers](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts). Implement [`IInboxReceiptLookup`](../Late4dTrain.Route66.Inbox/IInboxStore.cs) on custom stores or forward it through a store decorator for the same protection.

The inbox defers ordinary command construction so a duplicate can finish without creating a handler. A factory returning `ICommandHandler<T>` hides the implementation. With read-only lookup, Route66 checks for a commit first, then inspects the factory result on a miss. With a reservation-only custom store, expose an independent handler through its implementation type, an instance or a typed `Func<IServiceProvider, MyIndependentHandler>` delegate. An opaque factory without a recovery mapping is treated as ordinary in that configuration.

An event has one receipt for all ordinary subscribers in its group. Subscribers run in registration order. A later failure before commit rolls back earlier subscribers' enlisted writes and the next attempt starts with the first subscriber.

On broker routes, Route66 checks the envelope and media type before looking for a committed receipt. A duplicate can be acknowledged even when the current reader cannot decode it. On a miss, Route66 releases the lookup resources before decoding. The atomic reservation rechecks ownership if another replica commits during decoding. A fresh invalid delivery rolls back.

After the last optional event subscriber is removed, read-only lookup can still identify an old receipt. An empty group never reserves a new ID. A custom store that only supports reservations cannot prove previous ownership on this path. Keep compatible readers available throughout the redelivery window.

For [events shared with sagas](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts), a saga commit survives a later subscriber's rollback. Once the ordinary receipt commits, redelivery skips the subscriber callbacks and saga steps. Route66 can still retry sends saved for that delivery in saga registration order. A duplicate cancellation therefore leaves a replacement saga at the same key intact.

Use fresh IDs for nested Direct sends. Explicitly reusing an active caller's delivery identity would make the child wait for the caller to commit. Route66 rejects that send with `InvalidOperationException`.

`SendAsync` and `PublishAsync` through the context or injected router run immediately. A Direct recipient can run before the parent transaction commits. Queries, scheduling, external APIs and writes on independent connections also have their own effects. Keep these operations idempotent. If using both `UseInbox` and `UseOutbox`, give **each** an explicit, disjoint [handler selection](#isolate-event-subscribers). The outbox already records incoming receipts. Overlap or an unrestricted selection fails registration even across separate `AddRoute66` calls.

## Settings and schema

Pass `configuration.GetSection("Route66")` to `AddRoute66` and call `UseInbox` in code. The callback selects contracts and the store and can override the settings below. A configuration section alone leaves the inbox disabled. These are the defaults.

```json
{
  "Route66": {
    "Inbox": {
      "Store": { "EnsureCreated": false },
      "Retention": "7.00:00:00",
      "CleanupInterval": "00:01:00",
      "BatchSize": 1000
    }
  }
}
```

| Option | Behavior |
|---|---|
| `Store:EnsureCreated` | Provision the inbox schema on first handling or cleanup. Provision business tables separately. |
| `Retention` | Minimum age of a completed receipt before removal, at least one millisecond. Choose a period longer than expected retries, broker redeliveries and manual replays. |
| `CleanupInterval` | Delay after each cleanup pass. It must be at least one millisecond and fit a .NET timer. |
| `BatchSize` | Maximum expired receipts per manual purge and per default worker pass. Handler concurrency is independent. |
| `Cleanup` | Optional [worker catch-up limits](../../README.md#receipt-cleanup) for page size, number of pages, duration, jitter and error backoff. |

For deployment with separate schema permissions, run `await provider.GetRequiredService<IInboxStore>().InitializeAsync(token)` during provisioning, then leave `EnsureCreated` off at runtime. The [PostgreSQL definitions](../Late4dTrain.Route66.Inbox.PostgreSql/PostgreSqlInboxStore.cs) and [SQL Server definitions](../Late4dTrain.Route66.Inbox.SqlServer/SqlServerInboxStore.cs) create `dbo.route66_inbox` on SQL Server or `public.route66_inbox` on PostgreSQL with a composite primary key and a completed-receipt index. SQL Server uses transaction-owned application locks and `DATEDIFF_BIG`. PostgreSQL uses `ON CONFLICT` and `SKIP LOCKED`.

## Cleanup and monitoring

With [Operations](../Late4dTrain.Route66.Operations/README.md), select `Worker("receipt-cleaner", "inbox")` for local sweep health and `Work("expired-receipts", "inbox")` for this application's shared receipts. Each successful sweep updates its heartbeat even on an empty store. The attempt count tracks purge calls and the purge counter advances only after confirmed removal.

The [optional store query](IInboxStore.cs) uses the same clock and retention cutoff as cleanup. `OldestExpired` marks the instant the oldest remaining receipt became eligible for removal. Reading a sample never creates a table, reserves a receipt or changes retention. A custom store without `IInboxWorkQuery` reports unavailable. Count one observation per shared owner when combining replicas.

By default the Generic Host starts a cleanup worker that removes one page of expired receipts at startup and waits `CleanupInterval` after each pass, including failures. The default ceiling is **1,000 receipts per minute per worker**. Database latency reduces the actual rate. If 2,000 receipts become eligible each minute, one worker at the defaults will fall behind. To raise the ceiling, configure [worker catch-up](../../README.md#receipt-cleanup), increase the default batch size or shorten the interval. Use the same retention policy on all replicas.

Expiry only makes a receipt eligible for removal. Until cleanup deletes it, a duplicate still skips the ordinary handlers. After deletion the same delivery can run again. Without a running host, call `InboxMaintenance.PurgeAsync` periodically. It initializes the schema if enabled and returns the number removed for this application. This example bounds a catch-up job to ten pages.

```csharp
var maintenance = provider.GetRequiredService<InboxMaintenance>();
for (var page = 0; page < 10; page++)
{
    if (await maintenance.PurgeAsync(token) == 0)
    {
        break;
    }
}
```

Monitor `route66.skipped_messages` with `route66.skip_reason=inbox_duplicate`. The current activity also receives this tag. [Inbox logs](InboxLog.cs) report skipped duplicates (7001), commits (7002), purged counts (7003), purge failures (7004) and transaction disposal failures (7005). Check database permissions and availability if cleanup repeatedly fails.

## Test and custom stores

`UseInMemoryStore()` keeps receipts within one process and cannot enlist application writes. Its contents disappear on restart. For a custom [`IInboxStore`](IInboxStore.cs), select one registration form.

| Registration | Store lifetime |
|---|---|
| `inbox.UseStore(store)` | The caller owns the instance. Dispose it after all providers sharing it have stopped. |
| `inbox.UseStore(provider => new MyInboxStore(...))` | DI owns the singleton returned by the factory and disposes it with the provider. |

Reserve atomically per owner and ID, return `null` only for committed duplicates, roll back on uncommitted disposal and limit cleanup to expired completed receipts for that owner. Implement `IInboxSession` on relational transactions to expose their connection and transaction. See the [test guide](../Late4dTrain.Route66.Inbox.Tests/README.md) for the provider checks.

## Nested Direct deliveries

A nested call cannot reuse an active ancestor’s reservation. The guard checks the consumer, delivery key and storage resource before it opens a connection. Both features share this check. Keep their tables or collections separate because they have different storage contracts. Direct sends normally get a fresh ID.

For memory stores the resource is the store instance. For SQL it is the table or lock resource in the configured database. MongoDB uses the configured servers, database and collection. A connection factory can hide its target. Give independent databases distinct `ReservationDomain` values when they use the same resource names, and give aliases of one database the same value. See [nested deliveries](../../README.md#nested-deliveries-and-reservations). Wrappers should forward `IReservationDomain.ReservationDomain` and read-only lookup. If either store lacks a domain, the same consumer and delivery ID conflict with an active ancestor across both features.
