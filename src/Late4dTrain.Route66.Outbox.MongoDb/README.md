# MongoDB transactional outbox

`Late4dTrain.Route66.Outbox.MongoDb` adds MongoDB support to the [ordinary handler outbox](../Late4dTrain.Route66.Outbox/README.md). Only the provider package requires the MongoDB driver. Registering a [MongoDB saga store](../Late4dTrain.Route66.Sagas.MongoDb/README.md) does not enable this provider.

Use a transaction-capable replica set or sharded cluster. A single-member replica set works for local development. A standalone server cannot commit the business write and outbox receipt together. The provider will surface the error and will never switch to separate writes.

## Register the store

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Outbox.MongoDb
```

The package brings in the Outbox registration layer and MongoDB driver. Choose one of the following ways to register it.

- `outbox.UseMongoDbStore(database)` borrows an `IMongoDatabase`. Keep its client alive for the lifetime of the host.
- `outbox.UseMongoDbStore(connectionString, options => options.DatabaseName = "orders")` creates a client for the provider. The provider disposes the client. Supply credentials privately.
- `outbox.UseMongoDbStore()` reads `Route66:Outbox:Store` when you pass the `Route66` configuration section to `AddRoute66`. Set `ConnectionString` privately and optionally configure `DatabaseName` (default `route66`), `CollectionName` (default `route66_outbox`) and `EnsureCreated` (default `false`). A callback can override settings after binding. The explicit overloads use code settings.

Set `Store:ReservationDomain` or `options.ReservationDomain` to the same stable cluster label when different seed lists point at one cluster. Use distinct labels for independent clusters that share database and collection names. See [nested deliveries](../../README.md#nested-deliveries-and-reservations).

For a custom collection, use `outbox.UseMongoDbStore(database, options => options.CollectionName = "order_batches")`. Set `Store:EnsureCreated` to `true` when binding configuration or chain `.EnsureCreated()` in code to provision it automatically. Keep the application `Source`, database and collection name stable so replicas can find receipts and pending batches.

Use a long-lived `MongoClient` and a dedicated, unsharded outbox collection in the application's database. The application owns the client and should dispose it after the host has stopped.

For this example, reference `Microsoft.Extensions.Hosting` and the [Direct DI package](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md). Start with a Generic Host builder named `builder` and a `MongoClient` named `client` configured from private settings. The example registers the Direct routes for `PlaceOrder` and `OrderPlaced`. Register an `IEventHandler<OrderPlaced>` to observe the event after commit.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox.MongoDb;
using MongoDB.Bson;
using MongoDB.Driver;

var database = client.GetDatabase("orders");
builder.Services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseDirect(direct =>
    {
        direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>();
        direct.Publish<OrderPlaced>();
    });
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UseMongoDbStore(database).EnsureCreated();
    });
});

public sealed record PlaceOrder(string Id) : ICommand;
public sealed record OrderPlaced(string Id) : IEvent;

public sealed class PlaceOrderHandler(IMongoDbOutboxSession outbox) : ICommandHandler<PlaceOrder>
{
    public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        var orders = outbox.Database.GetCollection<BsonDocument>("orders");
        var order = new BsonDocument("_id", context.Message.Id);
        await orders.InsertOneAsync(outbox.Session, order, cancellationToken: token);
        await context.PublishAsync(new OrderPlaced(context.Message.Id), token);
    }
}
```

Use the **session overload** on each participating write or read. A write without `outbox.Session` is independent and can survive a failed handler. Resolve the scoped accessor through constructor injection and use its properties inside `HandleAsync`. Run session operations sequentially. Route66 owns commit, rollback and disposal.

## Provisioning and recovery

- `UseMongoDbStore(database)` defaults to `route66_outbox`. `EnsureCreated` creates the collection and pending and completed indexes on first use or sweep. To provision the store before startup, call `await new MongoDbOutboxStore(database, collectionName).InitializeAsync(token)` with the configured collection name. Provision your application collections separately.
- The receipt key combines the application owner and delivery identity. The provider uses snapshot reads and majority writes for the transaction. A duplicate business key is still a handler error. On a lost commit response, the provider retries that commit on the same session before checking for the specific reservation.
- A reservation conflict retries only the insert, before any handler runs. The retry window is 30 seconds and observes cancellation. A replica skips the handler only after a primary majority read confirms a committed receipt. A local read can justify waiting for replication. If cleanup removed the row, the store retries only a conflict on the receipt key. Unrelated unique-index failures propagate.
- Each ordered batch is stored as JSON in one BSON document. Keep it within MongoDB document and transaction limits. Avoid long-running external work inside a transaction. Use stable application sources and consistent routes across replicas.
- Dispatch uses server time and leases. A replacement worker resumes from the saved position. Consumers must tolerate duplicate delivery if sending succeeded before progress was saved. Cleanup checks both the receipt key and original reservation identifier, so a later commit under a reused key survives. Each pass removes at most 10,000 completed receipts.
- See [dispatch settings and operations](../Late4dTrain.Route66.Outbox/README.md#recovery-and-duplicates), [concurrency tests](../Late4dTrain.Route66.Outbox.Tests/MongoDbOutboxConcurrencyTests.cs) and [test instructions](../Late4dTrain.Route66.Outbox.Tests/README.md).
