# MongoDB transactional inbox

`Late4dTrain.Route66.Inbox.MongoDb` adds MongoDB transactions to the [handler inbox](../Late4dTrain.Route66.Inbox/README.md). A successful attempt commits the incoming receipt and the business operations that used the same MongoDB session. Another replica can then recognize a redelivery and skip the ordinary handlers.

Use a **transaction-capable replica set or sharded cluster**. A single-member replica set works for local development. A standalone MongoDB server cannot run this transaction and the error propagates. Use a dedicated, unsharded receipt collection so the composite `_id` is unique across the collection. Provision your application's collections separately.

## Register the provider

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Inbox.MongoDb
```

The package brings in the Inbox registration layer and MongoDB driver. Choose one of the following ways to register it.

- `inbox.UseMongoDbStore(database)` borrows an `IMongoDatabase`. Keep its client alive for the lifetime of the host.
- `inbox.UseMongoDbStore(connectionString, options => options.DatabaseName = "orders")` creates a client for the provider. The provider disposes the client. Supply credentials privately.
- `inbox.UseMongoDbStore()` reads `Route66:Inbox:Store` when you pass the `Route66` configuration section to `AddRoute66`. Set `ConnectionString` privately and optionally configure `DatabaseName` (default `route66`), `CollectionName` (default `route66_inbox`) and `EnsureCreated` (default `false`). A callback can override settings after binding. The explicit overloads use code settings.

Set `Store:ReservationDomain` or `options.ReservationDomain` to the same stable cluster label when different seed lists point at one cluster. Use distinct labels for independent clusters that share database and collection names. See [nested deliveries](../../README.md#nested-deliveries-and-reservations).

Choose a dedicated receipt collection before processing messages. Set `Store:EnsureCreated` to `true` when binding configuration or chain `.EnsureCreated()` in code to provision it automatically. Keep the application `Source`, database and collection name stable so replicas can recognize committed deliveries.

Reference this package, `Microsoft.Extensions.Hosting` and the [Direct DI package](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md). This example uses the .NET Generic Host with implicit usings and a private `ConnectionStrings__Orders` setting. Create the `orders` collection in the `orders` database before running the example. Keep one `MongoClient` alive for the lifetime of the host. The application owns it.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Inbox.MongoDb;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Configure the Orders database.");
using var client = new MongoClient(connection);
var database = client.GetDatabase("orders");

builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseDirect(direct => direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>());
    routes.UseInbox(inbox =>
    {
        inbox.For<PlaceOrder>();
        inbox.UseMongoDbStore(database).EnsureCreated();
    });
});

using var host = builder.Build();
await host.StartAsync();
try
{
    var router = host.Services.GetRequiredService<ICommandRouter>();
    await router.SendAsync(new PlaceOrder(Guid.NewGuid().ToString("N")));
}
finally
{
    await host.StopAsync();
}

public sealed record PlaceOrder(string Id) : ICommand;

public sealed class PlaceOrderHandler(IMongoDbInboxSession inbox) : ICommandHandler<PlaceOrder>
{
    public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        var orders = inbox.Database.GetCollection<BsonDocument>("orders");
        var order = new BsonDocument("_id", context.Message.Id);
        await orders.InsertOneAsync(inbox.Session, order, cancellationToken: token);
    }
}
```

Inject the scoped `IMongoDbInboxSession` and use its properties inside `HandleAsync`. Pass `inbox.Session` to **every participating read and write**. A write made without the session can survive a rollback. Await operations sequentially on this session and keep the transaction short. Route66 owns commit, abort and disposal.

## Failure and duplicate handling

- Replicas share the same database, receipt collection and application `Source`. The receipt `_id` combines application ownership and delivery identity. A unique-key error on the order itself remains a handler failure.
- The transaction uses primary reads, snapshot read concern and majority write concern. Skipping requires a majority read of the exact completed receipt. During reservation, the store retries write conflicts and waits for a locally visible matching receipt to reach majority confirmation.
- Cleanup can delete an expired receipt between a duplicate-key error and the lookup. If the conflict was on the receipt `_id` and the document has disappeared, the store retries the reservation. An unrelated unique-index violation still propagates. Reservation retries stop on cancellation or after a 30-second retry window, before the handler runs.
- If MongoDB reports `UnknownTransactionCommitResult`, the store retries the commit on the same session, up to three commit calls in total. It then checks for the exact reservation before propagating an unresolved error. It never reruns the handler as part of that commit check.
- A failed attempt can still leave an **immediate** outgoing command, event or external side effect. For durable outgoing work, choose the [MongoDB outbox](../Late4dTrain.Route66.Outbox.MongoDb/README.md) for that contract. Using both features requires [disjoint handler selections](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers) and separate receipt collections.
- [Saga state](../Late4dTrain.Route66.Sagas.MongoDb/README.md) commits independently. A committed receipt for a [shared event](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) skips the saga step on redelivery while allowing recovery of pending sends from the original delivery.

## Provisioning and cleanup

Use [bounded worker cleanup](../../README.md#receipt-cleanup) to catch up expired Inbox receipts. Watch the oldest expired age alongside collection scans, replication lag and write latency. Reduce `Cleanup.PageSize` if a single delete delays reservations. Retain the existing schema and verify the query plan against your owner and retention distribution before adding an index.

`UseMongoDbStore(database)` defaults to `route66_inbox`. Use `inbox.UseMongoDbStore(database, o => o.CollectionName = "receipts")` for a custom collection. `EnsureCreated` defaults to `false`. Enabling it creates the collection and `route66_inbox_completed` index at first use or cleanup. For deployment with separate schema permissions, run `await new MongoDbInboxStore(database, "route66_inbox").InitializeAsync(token)` ahead of the application using the configured collection name.

Cleanup uses the server clock and matches the original reservation when deleting expired receipts. This protects a new delivery that reused a key during a concurrent purge. Manual and default worker passes use `BatchSize`. Catch-up passes use `Cleanup.PageSize` and can remove several pages. This provider caps each page at 10,000 receipts. The default worker retains receipts for seven days and removes up to 1,000 per pass with a one-minute delay between passes.

The read-only expiry probe and cleanup both require scalar owner, receipt ID, reservation and completion fields. An array in any of those fields cannot count as another application's receipt or make a malformed row eligible for deletion. Inspect such rows separately before repairing them.

See [configuration and manual cleanup](../Late4dTrain.Route66.Inbox/README.md#cleanup-and-monitoring) for tuning and [the test guide](../Late4dTrain.Route66.Inbox.Tests/README.md) for replica set integration tests.
