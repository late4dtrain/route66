# Route66 Azure Table Storage saga store

`Late4dTrain.Route66.Sagas.AzureTableStorage` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per entity. A single write saves the JSON state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery). The saga name selects the partition and the correlation key selects the row.

**We don’t recommend Azure Table Storage for large sagas.** The [32,768 UTF-16 code unit limit](#limits) applies separately to the JSON for state, the entire pending message list and delivery history. Exceeding any one limit causes the write to fail. Even below the limit, [duplicate recovery](#operating-it) reads every pending batch in the saga’s partition and can slow down as the total pending data grows. For large sagas, consider [SQL Server, PostgreSQL or MongoDB](../Late4dTrain.Route66.Sagas/README.md#stores).

## Usage

The package requires `System.Text.Json` 10.0.16 or later for its .NET Standard 2.1 dependency graph. The minimum fixes [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and [CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89). Update the runtime on deployed .NET hosts as well. See the [package verification guide](../../build/dependency-audit.md) for the separate consumer and runtime checks.

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Sagas.AzureTableStorage
```

The package includes the saga registration layer and database driver. Choose one store per service collection. All replicas of the application must use the same storage account and table.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with one of the following registrations.

For Microsoft Entra authentication, supply your trusted HTTPS Table service endpoint and an application-owned `Azure.Core.TokenCredential` such as a managed identity credential. The application selects the identity and manages its lifetime. The SDK requests tokens from that credential. Scope [Table data permissions](https://learn.microsoft.com/en-us/azure/storage/tables/authorize-access-azure-active-directory) to the resources the application uses.

```csharp
sagas.UseAzureTableStorageStore(new Uri("https://example.table.core.windows.net"), credential);
```

For Azurite or a connection-string deployment, supply `connectionString` from private application settings.

```csharp
sagas.UseAzureTableStorageStore(connectionString);
```

The console example builds a service provider without starting a host. For initial setup, add this line immediately after `services.BuildServiceProvider()`, before publishing any events.

```csharp
await provider.EnsureSagaStoreCreatedAsync();
```

With the .NET Generic Host, use `sagas.UseAzureTableStorageStore(connectionString).EnsureCreated()` for automatic setup at startup. Start the host to run the background resender.

For [configuration binding](../../README.md#store-registration-and-configuration), pass `configuration.GetSection("Route66")` to `AddRoute66`. Configure either `Endpoint` and call `sagas.UseAzureTableStorageStore(o => o.Credential = credential)`, or supply `Route66__Sagas__Store__ConnectionString` privately and call `sagas.UseAzureTableStorageStore()`. Supplying both modes or omitting the credential for an endpoint fails at registration. Credentials are supplied only in code. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required for connection-string mode | Connects `Azure.Data.Tables` to the storage account or Azurite |
| `Endpoint` | Required for token mode | HTTPS service root without a table name, credentials, query or fragment |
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
| `HandledMessageIds` | Saga instance ID, owning source, recent delivery keys and any retry, deadline, marker or resume data. Keep this entire field within 32,768 UTF-16 code units, including space for lease IDs and failure metadata. |
| `MaintenanceTicks` | Earliest [deadline, lease or marker expiry](../Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers) in UTC ticks. Omitted when there is no work. The worker scans the matching partition in escaped row-key order. |
| `HasUnsentMessages` | Boolean written on every save so the resender can filter on it |
| `Timestamp`, `ETag` | Service-managed last modification time and version |

Every update replaces the entity. Additional properties added by hand disappear on the next save. Duplicate inserts, empty, wildcard or stale ETags and attempts to update or delete a missing entity raise `SagaConflictException`.

## Limits

- The store checks `State`, `UnsentMessages` and `HandledMessageIds` separately. Each JSON string can contain up to 32,768 UTF-16 code units. A longer value throws `InvalidOperationException` before that write. The limit applies to the entire pending message list, including metadata.
- Allow up to 1 KiB per escaped key and 1 MiB per entity. Check key lengths **after** escaping. For example, `order/42` becomes `order%2F42`. Non-ASCII text can expand considerably.
- The resender selects a single escaped saga partition, filters by `HasUnsentMessages` and `Timestamp`, and seeks after the last visited row key. It requests one physical page per read. It carries a continuation across empty pages and checks each candidate's ETag before dispatch. A row whose decoded key does not escape back to the stored `RowKey` is skipped. This keeps a malformed alias from moving the next seek past other rows. Table Storage may still scan many entities within the selected partition to find sparse matches.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) selects the row key and pending JSON for every pending entity in the matching saga partition, across all pages. Table Storage cannot filter inside this JSON. The client checks the first envelope's `InputReceipt` before reloading a candidate. A match in the body or a later message cannot move the queue forward. The check decodes escaped fields and skips batches with a missing or null receipt. Lookup cost grows with the total pending payload in the partition. The 100-record resender limit does not apply here.

The [resender](../Late4dTrain.Route66.Sagas/README.md#consistency) uses the application's clock for the cutoff and the service's `Timestamp` for each entity. It keeps one cutoff per pass and moves past blocked work without refreshing its timestamp. Configure `SagaReadLimits` for the maximum page size, number of pages, candidate count and elapsed read time per sweep.

For a manual lookup, escape both keys the same way as the store. These examples use the default table and an Azure CLI session already configured for the intended account.

```sh
az storage entity show --table-name Route66Sagas --partition-key 'checkout' --row-key 'order%2F42'
az storage entity query --table-name Route66Sagas --filter "HasUnsentMessages eq true" --select PartitionKey RowKey Timestamp
```

An entity with no `State` and pending messages must stay until delivery succeeds. Deleting it manually loses those messages. If scans are costly, increasing `UnsentMessageResendInterval` reduces their frequency and delays retries.

## Testing

Follow the [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) to opt in locally with `ROUTE66_AZURE_TABLES_CONNECTION_STRING`. The separate live workflow uses a short-lived data token and an isolated storage account. The contract tests use `Route66SagasTests` and the schema tests create additional tables with generated names.
