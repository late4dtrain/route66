# Route66 MongoDB saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in a MongoDB collection: one document per saga, whose `_id` is the saga's name and key, so MongoDB itself keeps them unique without an index. The state, the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently are fields of the same document, so a single-document write saves them together: a transactional outbox without multi-document transactions. Every update and delete checks a `version` field, so two messages for the same saga can't overwrite each other.

Built on `MongoDB.Driver` 3.13, which supports .NET Standard 2.1.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UseMongoDbStore(connectionString, mongoDb =>
    {
        mongoDb.DatabaseName = "dinners";     // optional
        mongoDb.CollectionName = "sagas";     // optional
    }).EnsureCreated();                       // optional: create the collection and its index at startup
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `MongoDbSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Any MongoDB connection string |
| `DatabaseName` | `route66` | The database |
| `CollectionName` | `route66_sagas` | The collection. MongoDB creates it on first use; `EnsureCreated()` also creates the resender's index. |

A saga's document:

```json
{
  "_id": { "sagaName": "late4dtrain.checkout", "sagaKey": "4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10" },
  "state": "{\"Total\":42,\"Status\":\"awaiting payment\"}",
  "unsentMessages": null,
  "handledMessageIds": "[\"8f0c…\",\"2b7e…\"]",
  "version": 2,
  "createdAt": ISODate("…"),
  "updatedAt": ISODate("…")
}
```


From configuration instead: `sagas.UseMongoDbStore()`, without a connection string, reads `Route66:Sagas:MongoDb`, which holds the options above and `EnsureCreated`. See [Configuration](../Late4dTrain.Route66.Sagas/README.md#configuration).

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| State is stored as JSON text, not as a BSON document | No value changes on the way through BSON: decimals keep their precision | Nothing, but the state can't be queried field by field |
| A saga document up to 16 MB, including the state and a step's unsent messages | MongoDB's document size limit | MongoDB rejects the write |
| Without `EnsureCreated()`, the resender's search scans the collection | `EnsureCreated()` creates the partial index `unsent` on `{ updatedAt: 1 }`, holding only documents with unsent messages | Slower searches in very large collections; create the index yourself if you don't use `EnsureCreated()` |

The store keeps one `MongoClient`, which pools connections, and disposes it with the container.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against MongoDB when `ROUTE66_MONGODB_CONNECTION_STRING` is set, and are skipped otherwise. They use the database `route66_tests`.
