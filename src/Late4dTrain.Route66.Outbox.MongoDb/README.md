# MongoDB transactional outbox

`Late4dTrain.Route66.Outbox.MongoDb` adds MongoDB support to the [transactional outbox](../Late4dTrain.Route66.Outbox/README.md) for producers and ordinary handlers. Only the provider package requires the MongoDB driver. Registering a [MongoDB saga store](../Late4dTrain.Route66.Sagas.MongoDb/README.md) does not enable this provider.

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

## Producing from an API or job

Set a stable `routes.Source` before calling `UseOutbox`. In the registration above set `outbox.EnableProducers = true` for both handlers and producers, or replace `outbox.For<PlaceOrder>()` with `outbox.ProducerOnly = true` to leave all handler policies unchanged. Provision the business collection and outbox indexes before opening an application transaction. For caller-owned sessions, pass `client.GetDatabase("orders")` to `UseMongoDbStore` and start the session on that same client instance.

Import `Late4dTrain.Route66.Outbox` and `Late4dTrain.Route66.Outbox.MongoDb`. Inject `IProducerOutbox producer`, supply an operation key for the logical request and a fingerprint of its immutable input, and use the session supplied to the callback. The following example accepts a business identifier named `orderId`.

```csharp
async Task SubmitAsync(IOutboxWriter writer, CancellationToken token)
{
    var mongo = writer.GetRequired<IMongoDbOutboxSession>();
    var orders = mongo.Database.GetCollection<BsonDocument>("orders");
    await orders.InsertOneAsync(mongo.Session, new BsonDocument("_id", orderId),
        cancellationToken: token);
    await writer.PublishAsync(new OrderPlaced(orderId), token);
}

var result = await producer.ExecuteAsync(operationKey, fingerprint, SubmitAsync, cancellationToken);
```

When the application controls the transaction, use `StageAsync` in place of `ExecuteAsync`. The returned `Staged` result is provisional. All business changes for the operation belong inside the reserved callback.

```csharp
using var session = await client.StartSessionAsync(cancellationToken: cancellationToken);
session.StartTransaction(new TransactionOptions(
    readConcern: ReadConcern.Snapshot, writeConcern: WriteConcern.WMajority));
try
{
    var staged = await producer.StageAsync(session, operationKey, fingerprint,
        SubmitAsync, cancellationToken);
    await session.CommitTransactionAsync(cancellationToken);
}
catch
{
    if (session.IsInTransaction)
    {
        await session.AbortTransactionAsync(CancellationToken.None);
    }
    throw;
}
```

The worker discovers committed messages by polling. Route66 never commits, retries or disposes a borrowed session. Roll back on every staging error, including a duplicate reservation. After leaving that transaction, check `await producer.FindAsync(operationKey, fingerprint, token)` to resolve a conflict or uncertain commit. A missing result alone cannot establish rollback. Keep the same key and fingerprint when retrying.

## Durable schedules

Use `writer.SchedulePublishAsync` or `writer.ScheduleSendAsync` in a producer callback, or inject `IOutboxScheduler` in an enrolled handler. Save the returned handle to request cancellation. A cancellation through the writer or scoped scheduler belongs to its transaction. A standalone `producer.CancelAsync(handle, token)` runs in its own transaction. Only an unleased child before its original due time is cancellable.

Each scheduled message occupies a separate document. The store rounds the UTC due time upward to milliseconds and uses the server clock for claims. Deferral changes only availability. Immediate work can complete while future work is still pending. The parent receipt holds the operation result and the outstanding count, including any immediate batch. Child completion or cancellation clears the payload and decrements the count in one transaction. Parent retention begins when the final item finishes, including when a handler schedules messages without sending immediately.

With [quarantine enabled](../Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume), an atomic update records `recoveryData` and the `quarantineRevision` and removes `availableAt`. The original receipt and outstanding count remain in force. A conditional resume restores eligibility. A failed child that eventually succeeds leaves a payload-free audit document until retention.

The worker excludes documents carrying a quarantine revision from claims even if an availability timestamp remains. Documents whose `recoveryData` is an array or another invalid BSON type are excluded from claims. Quarantine listings identify them as `invalid_record` and block resume. Investigate those documents directly in the collection before restoring them from a trusted source.

## Provisioning and recovery

[Renewable leases](../Late4dTrain.Route66.Outbox/README.md#renewable-leases) use server time and a conditional update per heartbeat. Budgeted sends store a separate opaque string in `attemptData` until a checkpoint or failure write. A replacement claim retains the marker for reconciliation. Leave enough space for this marker and recovery metadata within the document size limit.

Use [bounded worker cleanup](../../README.md#receipt-cleanup) to catch up expired Outbox receipts. Watch the oldest expired age alongside collection scans, replication lag and write latency. Reduce `Cleanup.PageSize` if a single delete delays claims or checkpoints. Retain the existing schema and verify the query plan against your owner and retention distribution before adding an index.

The [backlog probe](../Late4dTrain.Route66.Outbox/README.md#monitoring-and-test-stores) uses a read-only aggregate and the MongoDB server clock. It shares the worker's scalar checks for dispatchable records. Provision the partial `route66_quarantine` index over `_id.owner` and `_id.id` for rows carrying `quarantineRevision` alongside the pending and completed indexes. The probe never creates indexes.

Observations, worker scans and cleanup require scalar owner and receipt ID fields. Records with array-valued keys remain for manual inspection. A quarantine marker takes precedence over stale availability, lease or completion fields. It cannot count as active or expired work.

Use a deployment identity with collection and index creation permissions for setup. Leave `EnsureCreated` off in the application after provisioning. The aggregate reads one owner using the collection's `find` permission. Keep normal transactional write permissions for dispatch. Restrict access to the collection because it also holds message bodies.

- `UseMongoDbStore(database)` defaults to `route66_outbox`. `EnsureCreated` creates the collection and the pending, completed and quarantine indexes on first use or sweep. To provision the store before startup, call `await new MongoDbOutboxStore(database, collectionName).InitializeAsync(token)` with the configured collection name. Provision your application collections separately.
- The receipt key combines the application owner and delivery identity. For transactions it owns, the provider uses snapshot reads and majority writes. A duplicate business key is still a handler error. On a lost commit response, the provider retries that commit on the same session before checking for the specific reservation. Caller-owned transactions use the caller's read and write concerns.
- A reservation conflict retries only the insert, before any handler runs. The retry window is 30 seconds and observes cancellation. A replica skips the handler only after a primary majority read confirms a committed receipt. A local read can justify waiting for replication. If cleanup removed the row, the store retries only a conflict on the receipt key. Unrelated unique-index failures propagate.
- Each ordered batch is stored as JSON in one BSON document. Keep the batch, operation result and children within MongoDB document and transaction limits. Avoid long-running external work inside a transaction. Use stable application sources and consistent routes across replicas.
- Repeating initialization preserves pending work and the indexes for claims and cleanup. Each committed parent requires a string reservation ID and a 32-bit integer outstanding count. Missing or array-valued accounting fields exclude a parent from claims and cleanup. A scheduled child needs both parent identifiers and a due date before a worker can claim it.
- Dispatch uses server time and leases. A replacement worker resumes from the saved position. Consumers must tolerate duplicate delivery if sending succeeded before progress was saved. Cleanup checks both the receipt key and original reservation identifier, so a later commit under a reused key survives. Each pass removes at most 10,000 completed receipts.
- See [dispatch settings and operations](../Late4dTrain.Route66.Outbox/README.md#recovery-and-duplicates), [concurrency tests](../Late4dTrain.Route66.Outbox.Tests/MongoDbOutboxConcurrencyTests.cs) and [test instructions](../Late4dTrain.Route66.Outbox.Tests/README.md).
