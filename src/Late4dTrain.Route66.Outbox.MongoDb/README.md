# MongoDB transactional outbox

`Late4dTrain.Route66.Outbox.MongoDb` adds MongoDB support to the [ordinary handler outbox](../Late4dTrain.Route66.Outbox/README.md). Only the provider package requires the MongoDB driver. Registering a [MongoDB saga store](../Late4dTrain.Route66.Sagas.MongoDb/README.md) does not enable this provider.

Use a transaction-capable replica set or sharded cluster. A single-member replica set works for local development. A standalone server cannot commit the business write and outbox receipt together. The provider will surface the error and will never switch to separate writes.

## Register the store

```sh
dotnet add package Late4dTrain.Route66.Outbox.MongoDb
```

The package brings in the Outbox registration layer and MongoDB driver. Choose one of the following ways to register it.

- `outbox.UseMongoDbStore(database)` borrows an `IMongoDatabase`. Keep its client alive for the lifetime of the host.
- `outbox.UseMongoDbStore(connectionString, options => options.DatabaseName = "orders")` creates a client for the provider. The provider disposes the client. Supply credentials privately.
- `outbox.UseMongoDbStore()` reads `Route66:Outbox:Store` when you pass the `Route66` configuration section to `AddRoute66`. Set `ConnectionString` privately and optionally configure `DatabaseName` (default `route66`), `CollectionName` (default `route66_outbox`) and `EnsureCreated` (default `false`). A callback can override settings after binding. The explicit overloads use code settings.

When migrating, replace `UseMongoDb(database, collectionName)` with `UseMongoDbStore(database, options => options.CollectionName = collectionName)`. Move automatic setup to `Store:EnsureCreated` or chain `.EnsureCreated()`. Keep the original database, collection and application source to preserve receipts.

Use a long-lived `MongoClient` and a dedicated, unsharded outbox collection in the application's database. The application owns the client and should dispose it after the host has stopped. This example assumes an existing Generic Host builder, a `MongoClient client` configured from private settings and a Direct route for `OrderPlaced`.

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

- `UseMongoDbStore(database)` defaults to `route66_outbox`. `EnsureCreated` creates the collection and pending and completed indexes on first use or sweep. To run provisioning separately, call `await new MongoDbOutboxStore(database).InitializeAsync(token)` with the same collection name. Provision your application collections separately.
- The receipt key combines the application owner and delivery identity. The provider uses snapshot reads and majority writes for the transaction. A duplicate business key is still a handler error. On a lost commit response, the provider retries that commit on the same session before checking for the specific reservation.
- Each ordered batch is stored as JSON in one BSON document. Keep it within MongoDB document and transaction limits. Avoid long-running external work inside a transaction. Use stable application sources and consistent routes across replicas.
- Dispatch uses server time and leases. A replacement worker resumes from the saved position. Consumers must tolerate duplicate delivery if sending succeeded before progress was saved. Cleanup removes completed receipts only, at most 10,000 per pass.
- See [dispatch settings and operations](../Late4dTrain.Route66.Outbox/README.md#recovery-and-duplicates) and [test instructions](../Late4dTrain.Route66.Outbox.Tests/README.md).
