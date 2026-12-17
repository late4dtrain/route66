# Route66 Azure Table Storage saga store

For [key migrations](../Late4dTrain.Route66.Sagas/README.md#migrating-existing-keys), use a separate destination table and the provider's escaping for partition and row keys. Preserve state, pending messages, history and the pending flag. Azure Tables assigns new ETags and modification times. Stop old writers and invalidate all cached versions before cutover. Use the newly returned ETag for subsequent conditional writes and allow for the new resend cutoff.

`Late4dTrain.Route66.Sagas.AzureTableStorage` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per entity. A single write saves the JSON state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery). The saga name selects the partition and the correlation key selects the row.

**We don’t recommend Azure Table Storage for large sagas.** The [32,768 UTF-16 code unit limit](#limits) applies separately to the JSON for state, the entire pending message list and delivery history. Exceeding any one limit causes the write to fail. Even below the limit, [duplicate recovery](#operating-it) reads every pending batch in the saga’s partition and can slow down as the total pending data grows. For large sagas, consider [SQL Server, PostgreSQL or MongoDB](../Late4dTrain.Route66.Sagas/README.md#stores).

## Usage

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Sagas.AzureTableStorage
```

The package includes the saga registration layer and database driver. Choose one store per service collection. All replicas of the application must use the same storage account and table.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UseAzureTableStorageStore(connectionString);
```

The console example builds a service provider without starting a host. For initial setup, add this line immediately after `services.BuildServiceProvider()`, before publishing any events.

```csharp
await provider.EnsureSagaStoreCreatedAsync();
```

With the .NET Generic Host, use `sagas.UseAzureTableStorageStore(connectionString).EnsureCreated()` for automatic setup at startup. Start the host to run the background resender.

For [configuration binding](../../README.md#store-registration-and-configuration), pass `configuration.GetSection("Route66")` to `AddRoute66` and call `sagas.UseAzureTableStorageStore()`. Supply `Route66__Sagas__Store__ConnectionString` privately. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects `Azure.Data.Tables` to the storage account or Azurite |
| `TableName` | `Route66Sagas` | Use 3 to 63 letters or digits, starting with a letter |
| `EnsureCreated` | `false` | Creates the table if missing when the host starts |

To choose a table in code, use `sagas.UseAzureTableStorageStore(connectionString, tables => tables.TableName = "DinnerSagas")`. The store saves state, pending sends and delivery history in one saga entity. It cannot enlist ordinary business writes. Route66 has no Azure Tables Inbox or Outbox provider for ordinary handlers.

## The table

Automatic setup needs permission to create tables. To provision the table separately, create a table matching `TableName` in the selected storage account before dispatch.

| Property | Stored value |
|---|---|
| `PartitionKey`, `RowKey` | Saga name and key, each escaped with `Uri.EscapeDataString` |
| `State` | Serialized saga state, omitted once the saga completes or is cancelled |
| `UnsentMessages` | Pending commands and events with the input delivery identity, omitted when empty |
| `HandledMessageIds` | Saga instance ID, owning source and recent delivery keys, omitted when absent |
| `HasUnsentMessages` | Boolean written on every save so the resender can filter on it |
| `Timestamp`, `ETag` | Service-managed last modification time and version |

Every update replaces the entity. Additional properties added by hand disappear on the next save. Duplicate inserts, empty, wildcard or stale ETags and attempts to update or delete a missing entity raise `SagaConflictException`.

## Limits

- The store checks `State`, `UnsentMessages` and `HandledMessageIds` separately. Each JSON string can contain up to 32,768 UTF-16 code units. A longer value throws `InvalidOperationException` before that write. The limit applies to the entire pending message list, including metadata.
- Allow up to 1 KiB per escaped key and 1 MiB per entity. Check key lengths **after** escaping. For example, `order/42` becomes `order%2F42`. Non-ASCII text can expand considerably.
- Azure Table Storage scans across partitions for the resender. It filters by `HasUnsentMessages` and `Timestamp`, then returns keys for up to 100 matches per sweep. The scan cost can grow with the table even if very few messages are pending.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) selects the row key and pending JSON for every pending entity in the matching saga partition, across all pages. Table Storage cannot filter inside this JSON. The client checks the first envelope's `InputReceipt` before reloading a candidate. A match in the body or a later message cannot move the queue forward. Escaped fields and batches with a missing or null receipt remain eligible for verification. Lookup cost grows with the total pending payload in the partition. The 100-record resender limit does not apply here.

The [resender](../Late4dTrain.Route66.Sagas/README.md#consistency) uses the application's clock for the cutoff and the service's `Timestamp` for each entity. On a full sweep, it tries to rewrite failed entries with the same pending messages and a matching ETag. This refreshes the timestamp so later keys can be reached during the same pass.

For a manual lookup, escape both keys the same way as the store. These examples use the default table and an Azure CLI session already configured for the intended account.

```sh
az storage entity show --table-name Route66Sagas --partition-key 'checkout' --row-key 'order%2F42'
az storage entity query --table-name Route66Sagas --filter "HasUnsentMessages eq true" --select PartitionKey RowKey Timestamp
```

An entity with no `State` and pending messages must stay until delivery succeeds. Deleting it manually loses those messages. If scans are costly, increasing `UnsentMessageResendInterval` reduces their frequency and delays retries.

## Testing

Follow the [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) to opt in with `ROUTE66_AZURE_TABLES_CONNECTION_STRING`. Use Azurite or a dedicated test account. The contract tests use `Route66SagasTests` and the schema tests create additional tables with generated names.
