# Route66 MongoDB saga store

`Late4dTrain.Route66.Sagas.MongoDb` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per document. A single write saves the JSON state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery). The embedded `_id` combines the saga name and correlation key.

To enlist ordinary handler writes in a separate MongoDB transaction, choose the [MongoDB inbox](../Late4dTrain.Route66.Inbox.MongoDb/README.md) or the [MongoDB outbox](../Late4dTrain.Route66.Outbox.MongoDb/README.md).

## Usage

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Sagas.MongoDb
```

The package includes the saga registration layer and database driver. Choose one store per service collection. All replicas of the application must use the same database and collection.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UseMongoDbStore(connectionString);
```

The console example builds a service provider without starting a host. For initial setup, add this line immediately after `services.BuildServiceProvider()`, before publishing any events.

```csharp
await provider.EnsureSagaStoreCreatedAsync();
```

With the .NET Generic Host, use `sagas.UseMongoDbStore(connectionString).EnsureCreated()` for automatic setup at startup. Start the host to run the background resender.

For [configuration binding](../../README.md#store-registration-and-configuration), pass `configuration.GetSection("Route66")` to `AddRoute66` and call `sagas.UseMongoDbStore()`. Supply `Route66__Sagas__Store__ConnectionString` privately. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects the MongoDB driver to the server |
| `DatabaseName` | `route66` | Database selected by the store |
| `CollectionName` | `route66_sagas` | Collection for all saga types |
| `EnsureCreated` | `false` | Creates the collection and the resender's index when the host starts |

A connection string creates one `MongoClient` per store. The DI container disposes the store and its client. If you construct a `MongoDbSagaStateStore` directly, dispose the store yourself.

For an application-provided `IMongoDatabase` use `sagas.UseMongoDbStore(database)`. The caller owns the client. The supplied database fixes the database name and excludes a connection string. To choose a custom collection, use `sagas.UseMongoDbStore(database, options => options.CollectionName = "sagas")`. Explicit overloads use code settings for the store.

## The collection

MongoDB can create a collection on first write. Automatic setup creates partial indexes for pending sends and [deadlines and completion markers](../Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers). To provision them separately with the default database and collection, run these commands in `mongosh`.

```js
db.getSiblingDB("route66").route66_sagas.createIndex(
    { updatedAt: 1 },
    { name: "unsent", partialFilterExpression: { unsentMessages: { $type: "string" } } }
)
db.getSiblingDB("route66").route66_sagas.createIndex(
    { "_id.sagaName": 1, maintenanceTicks: 1 },
    { name: "due", partialFilterExpression: { maintenanceTicks: { $type: "long" } } }
)
db.getSiblingDB("route66").route66_sagas.createIndex(
    { "_id.sagaName": 1, "_id.sagaKey": 1 },
    { name: "saga_keys", collation: { locale: "simple" } }
)
```

If you choose different names, use them in the command too. An index named `unsent` with different options will cause automatic setup to fail. The store uses the same string-type predicate when looking up pending messages, so MongoDB can use the partial index.

## Limits

The entire BSON document, including the key, timestamps and all pending messages, must fit within 16 MiB. The fields `state` and `unsentMessages` each hold a JSON string or BSON null. The engine always writes a JSON string for `handledMessageIds`. Duplicate recovery and the hosted resender both exclude BSON arrays in `unsentMessages` before reading any batch. To inspect individual state fields, parse the JSON string.

## Consistency

Use the default simple collection collation. Language-specific collations can equate distinct identities. Run `await store.ValidateKeyComparisonAsync(token)` on a provisioned `MongoDbSagaStateStore` as a read-only deployment check with permission to list collections. It fails with `InvalidOperationException` if the collection is missing or has a non-simple collation.

The store reads state and pending delivery ownership from the primary. It preserves the configured read and write concerns, including majority acknowledgement. An unacknowledged write concern fails store construction because it cannot confirm a successful insert or a key conflict.

- Each insert starts the `version` counter at a random offset. This protects a new saga from stale writes when it reuses a deleted saga's key.
- Each update checks and increments the version, and each delete checks it. Duplicate inserts, invalid versions and stale writes raise `SagaConflictException`.
- Completion and cancellation clear `state`. A document with null state and pending messages must stay until delivery succeeds. Deleting it manually loses those messages.
- The store sets `createdAt` and `updatedAt` with `DateTime.UtcNow` on the writing host. The resender computes its cutoff using the application's `TimeProvider`. Keep host clocks aligned to avoid early or late retries.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) checks pending documents for the exact saga name and a matching delivery identity. The store narrows the search with a text filter, then streams the projected JSON in batches and checks the first envelope's `InputReceipt`. This handles escaped or reordered fields and excludes missing receipts and matches elsewhere in the batch. The runner reloads each candidate and checks ownership and the first pending message before replay.

The [resender](../Late4dTrain.Route66.Sagas/README.md#bounded-scans-and-inspection) can seek the exact name and last key in the `saga_keys` index with simple collation. It selects only the identifier and version before loading a record. Each pass keeps its `updatedAt` cutoff and advances beyond blocked or failed sends. The store checks the exact `_id` document shape and the string types of its two fields before limiting the page. A missing, numeric, array-valued, reordered or extended identity cannot mask a later valid key. Paging also excludes unreadable field types and invalid maintenance ticks before applying the limit. Repair damaged documents separately.

When matching the entire `_id`, put `sagaName` before `sagaKey` to preserve BSON field order. These examples use the default database and collection.

```js
const sagas = db.getSiblingDB("route66").route66_sagas

sagas.findOne({ _id: { sagaName: "checkout", sagaKey: "<key>" } })

// Pending messages, including those retained after a saga ends.
sagas.find({ unsentMessages: { $type: "string" } }, { _id: 1, updatedAt: 1 })
     .sort({ updatedAt: 1 })

// Count only running sagas.
sagas.aggregate([
    { $match: { state: { $type: "string" } } },
    { $group: { _id: "$_id.sagaName", running: { $sum: 1 } } }
])
```

## Testing

The [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) covers local checks and live runs. Set `ROUTE66_MONGODB_CONNECTION_STRING` only for a disposable server. The contract and [index tests](../Late4dTrain.Route66.Sagas.Tests/MongoDbSagaStoreIndexTests.cs) use `route66_tests`. Schema tests create separate databases with generated names.
