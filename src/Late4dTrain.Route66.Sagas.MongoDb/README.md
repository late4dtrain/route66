# Route66 MongoDB saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in a MongoDB collection: one document per saga, whose `_id` is the saga's name and key, so MongoDB itself keeps them unique without an index. The state, the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently are fields of the same document, so a single-document write saves them together: a transactional outbox without multi-document transactions. Every update and delete checks a `version` field, so two messages for the same saga can't overwrite each other.

Built on `MongoDB.Driver` 3.13.0, which supports .NET Standard 2.1. Driver 3 needs MongoDB 4.0 or later.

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
  "version": NumberLong(2),
  "createdAt": ISODate("…"),
  "updatedAt": ISODate("…")
}
```

Every field is always present: the three JSON fields are written as `null` rather than left out, and the timestamps are BSON dates taken from the **application's** clock, not the server's — so the resender is sensitive to clock skew between hosts in a way the SQL stores aren't.

**The `_id`'s field order matters.** MongoDB compares embedded documents field by field, in order, so a lookup by `_id` must put `sagaName` before `sagaKey`. `db.route66_sagas.find({_id: {sagaKey: "…", sagaName: "…"}})` finds nothing. Querying `_id.sagaName` on its own works normally.

From configuration instead: `sagas.UseMongoDbStore()`, without a connection string, reads `Route66:Sagas:MongoDb`, which holds the options above and `EnsureCreated`. See [Configuration](../Late4dTrain.Route66.Sagas/README.md#configuration).

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| State is stored as JSON text, not as a BSON document | No value changes on the way through BSON: decimals keep their precision | Nothing, but the state can't be queried field by field |
| A saga document up to 16 MB, including the state and a step's unsent messages | MongoDB's document size limit | MongoDB rejects the write |
| The resender's search scans the collection | See below | Slower searches in very large collections |

**The resender's search is a collection scan today.** `EnsureCreated()` creates an index named `unsent` on `{ updatedAt: 1 }`, with the partial filter `{ unsentMessages: { $type: "string" } }`, but the resender looks for `{ unsentMessages: { $ne: null } }`. MongoDB only uses a partial index when the query's predicate is provably narrower than the filter, and `$ne: null` isn't, so the index is never chosen and the search scans every document. `explain()` on the query reports `COLLSCAN` with the index in place. It costs correctness nothing — the resender still finds what it should — but in a large collection it costs a scan every `UnsentMessageResendInterval`. Keep the collection to running sagas, and treat a large one as a signal that sagas aren't finishing.

Re-running `EnsureCreated()` is safe only while the index definition doesn't change: an existing index named `unsent` with different options makes `createIndexes` fail with `IndexOptionsConflict`. Drop the old index first.

## Consistency

Every write is a single-document operation, so each is atomic on its own and no multi-document transaction is used: `insertOne` for a new saga, `updateOne` filtered by `_id` and `version` for a change, `deleteOne` for a finish. A conflict is simply a filter that matched nothing.

No read or write concern is set, so the connection string's defaults apply. On a replica set, give it a connection string whose read concern won't serve a stale version from a secondary.

## Operating it

```js
// One saga: field order matters.
db.route66_sagas.find({_id: {sagaName: "checkout", sagaKey: "<key>"}})

// Sagas whose messages haven't gone out.
db.route66_sagas.find({unsentMessages: {$ne: null}}).sort({updatedAt: 1})

// How many of each saga are running.
db.route66_sagas.aggregate([{$group: {_id: "$_id.sagaName", running: {$sum: 1}}}])

// The index EnsureCreated() creates, if you'd rather create it yourself.
db.route66_sagas.createIndex({updatedAt: 1}, {name: "unsent", partialFilterExpression: {unsentMessages: {$type: "string"}}})
```

Deleting a document ends that saga and loses any unsent messages in it.

**Permissions.** `EnsureCreated()` needs `createCollection` and `createIndex`; the application then needs only read and write on the collection.

The store keeps one `MongoClient`, which pools connections. Registered through `UseMongoDbStore`, the container disposes it; constructed by hand, dispose it yourself.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against MongoDB when `ROUTE66_MONGODB_CONNECTION_STRING` is set, and are skipped otherwise. They use the database `route66_tests`.
