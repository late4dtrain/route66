# Route66 Azure Table Storage saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in an Azure Storage table: one entity per saga, with the saga name as partition key and the saga key as row key. The state, the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently are properties of the same entity (`State`, `UnsentMessages`, `HandledMessageIds`, and a `HasUnsentMessages` flag), so they are written together: a transactional outbox without batch transactions. The entity's ETag is its version, so Azure itself rejects an update or delete based on a stale read.

Built on `Azure.Data.Tables` 12.13.0. It works with Azure Storage and Azurite, and with Azure Cosmos DB for Table — though see the note on the resender below before choosing Cosmos.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UseAzureTableStore(connectionString, tables =>
    {
        tables.TableName = "DinnerSagas";   // optional
    }).EnsureCreated();                     // optional: create the table at startup
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `AzureTableSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | A storage account connection string |
| `TableName` | `Route66Sagas` | The table: letters and digits, starting with a letter, 3 to 63 characters |


From configuration instead: `sagas.UseAzureTableStore()`, without a connection string, reads `Route66:Sagas:AzureTables`, which holds the options above and `EnsureCreated`. See [Configuration](../Late4dTrain.Route66.Sagas/README.md#configuration).

## The table

The table has to exist before the application handles messages. Either call `EnsureCreated()` as above, and the store creates it when the application starts — it needs permission to create a table, and there are no indexes to add — or create a table with that name in your infrastructure. That's the whole schema: tables have none.

A saga's entity:

| Property | Type | What it is |
|---|---|---|
| `PartitionKey` | String | The saga's name, URI-escaped |
| `RowKey` | String | The saga's key, URI-escaped |
| `State` | String | The state as JSON. Left out of the entity when there is none. |
| `UnsentMessages` | String | The messages a step saved but hasn't sent. Left out when there are none. |
| `HandledMessageIds` | String | The recently handled message IDs. Left out when there are none. |
| `HasUnsentMessages` | Boolean | Always written; what the resender filters on |
| `Timestamp`, `ETag` | — | Azure's own. The ETag is the saga's version. |

Each save replaces the whole entity, so a property that no longer has a value disappears rather than being set to null — and any property added by hand is wiped by the next step.

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| State up to 32,768 characters, and the same for a step's unsent messages and for the handled message IDs | A string property holds at most 64 KiB of UTF-16. The default 100 IDs take about 4,000 characters. | `InvalidOperationException` before anything is sent |
| The resender's search scans every partition | It filters on `HasUnsentMessages` and the entities' `Timestamp`, which the table service can't index | Slower searches in very large tables |
| Saga names and keys up to 1,024 characters each **after escaping** | Azure's limit for partition and row keys | Azure rejects the write |
| Names and keys are URI-escaped | Azure doesn't allow `/`, `\`, `#`, `?` or control characters in keys | Nothing; escaping is reversible, but the keys you see in the table are escaped |
| An entity up to 1 MiB in all | Azure's limit | Azure rejects the write |
| Deleting a saga that is already gone is a conflict | The Azure client reports it as success, which would hide two messages finishing the same saga | `SagaConflictException`, after which the step runs again |

Escaping is per character, so the 1,024-character limit is a limit on the *escaped* key: an ASCII key can be about 1,024 characters, but one written in a non-Latin script expands to up to nine characters each, leaving room for only a hundred or so. Keys that aren't plain ASCII need checking against the escaped length, not the one you can see.

## Operating it

Because keys are escaped in the table but logged in plain text, looking a saga up by hand means escaping its key the same way — `Uri.EscapeDataString`, or any URL-encoder:

```
# One saga, in the Azure CLI; both keys are escaped.
az storage entity show --table-name Route66Sagas --partition-key 'checkout' --row-key '4f7e1a52-2a6b-4bb7-9a83-0d0b8d1c2f10'

# Sagas whose messages haven't gone out.
az storage entity query --table-name Route66Sagas --filter "HasUnsentMessages eq true"
```

Deleting an entity ends that saga and loses any unsent messages in it.

**The resender scans the table.** Its filter, `HasUnsentMessages eq true and Timestamp lt …`, crosses every partition and the table service can't index either property, so each sweep costs a scan that grows with the table. On Azure Storage that's latency; on Cosmos DB for Table it's billed request units every `UnsentMessageResendInterval`. Keep the table to running sagas, lengthen the interval if the table is large, and prefer another store if sagas are many and long-lived.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against Azure Table Storage or Azurite when `ROUTE66_AZURE_TABLES_CONNECTION_STRING` is set, and are skipped otherwise. They use the table `Route66SagasTests`.
