# Route66 Azure Table Storage saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in an Azure Storage table: one entity per saga, with the saga name as partition key and the saga key as row key. The state, the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently are properties of the same entity (`State`, `UnsentMessages`, `HandledMessageIds`, and a `HasUnsentMessages` flag), so they are written together: a transactional outbox without batch transactions. The entity's ETag is its version, so Azure itself rejects an update or delete based on a stale read.

Built on `Azure.Data.Tables` 12.13, which supports .NET Standard 2.0. It works with Azure Storage, Azure Cosmos DB for Table, and Azurite.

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

The table has to exist before the application handles messages. Either call `EnsureCreated()` as above, and the store creates it when the application starts, or create it in your infrastructure.

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| State up to 32,768 characters, and the same for a step's unsent messages and for the handled message IDs | A string property holds at most 64 KiB of UTF-16. The default 100 IDs take about 4,000 characters. | `InvalidOperationException` before anything is sent |
| The resender's search scans every partition | It filters on `HasUnsentMessages` and the entities' `Timestamp`, which the table service can't index | Slower searches in very large tables |
| Saga names and keys up to about 1 KiB each, after escaping | Azure's limit for partition and row keys | Azure rejects the write |
| Names and keys are URI-escaped | Azure doesn't allow `/`, `\`, `#`, `?` or control characters in keys | Nothing; escaping is reversible, but the keys you see in the table are escaped |
| Deleting a saga that is already gone is a conflict | The Azure client reports it as success, which would hide two messages finishing the same saga | `SagaConflictException`, after which the step runs again |

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against Azure Table Storage or Azurite when `ROUTE66_AZURE_TABLES_CONNECTION_STRING` is set, and are skipped otherwise. They use the table `Route66SagasTests`.
