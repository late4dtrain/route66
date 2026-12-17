# Route66 SQL Server saga store

`Late4dTrain.Route66.Sagas.SqlServer` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per row. A single write saves the JSON state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery). The primary key combines the saga name and correlation key.

## Usage

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Sagas.SqlServer
```

The package includes the saga registration layer and database driver. Choose one store per service collection. All replicas of the application must use the same database, schema and table.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UseSqlServerStore(connectionString);
```

The console example builds a service provider without starting a host. For initial setup, add this line immediately after `services.BuildServiceProvider()`, before publishing any events.

```csharp
await provider.EnsureSagaStoreCreatedAsync();
```

With the .NET Generic Host, use `sagas.UseSqlServerStore(connectionString).EnsureCreated()` for automatic setup at startup. Start the host to run the background resender.

For [configuration binding](../../README.md#store-registration-and-configuration), pass `configuration.GetSection("Route66")` to `AddRoute66` and call `sagas.UseSqlServerStore()`. Supply `Route66__Sagas__Store__ConnectionString` privately. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects `Microsoft.Data.SqlClient` to an existing database |
| `Schema` | `dbo` | Schema containing the table |
| `TableName` | `Route66Sagas` | Table name and basis for the constraint and index names |
| `UseExactKeys` | `false` | Select the version 2 binary primary key layout |
| `EnsureCreated` | `false` | Creates missing schema objects when the host starts |

You can also supply `Func<SqlConnection>` or `Func<IServiceProvider, SqlConnection>`, for example `sagas.UseSqlServerStore(() => new SqlConnection(connectionString))`. Return a fresh connection for each call. The store opens it if needed and disposes it even after a failed open. Resolve only singleton dependencies in a DI-aware factory. Choose a factory or a connection string. Both forms take store settings from code.

## The table

Create the database first. Automatic setup requires permission to create schemas, tables and indexes. To choose a schema in code, use `sagas.UseSqlServerStore(connectionString, sql => sql.Schema = "messaging")`.

To provision the table separately, run the script returned by `SqlServerSagaStateStore.GetCreateTableScript(options)` from `Late4dTrain.Route66.Sagas.SqlServer` with the same options as the application. The script checks for missing objects and leaves existing definitions in place. After provisioning, the store uses `SELECT`, `INSERT`, `UPDATE` and `DELETE`.

The default schema and table yield this structure, shown without the existence checks.

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaName] NVARCHAR(200) NOT NULL,
    [SagaKey] NVARCHAR(250) NOT NULL,
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaName], [SagaKey])
);
CREATE INDEX [IX_Route66Sagas_Unsent] ON [dbo].[Route66Sagas] ([UpdatedAt])
WHERE [UnsentMessages] IS NOT NULL;
```

## Exact keys

The legacy table inherits the database collation. A case-insensitive collation can select the same workflow for `AbC` and `abc`. Trailing spaces can also compare equal. To distinguish exact names and keys on a new table, use the version 2 layout.

```csharp
sagas.UseSqlServerStore(connectionString, sql =>
{
    sql.TableName = "Route66ExactSagas";
    sql.UseExactKeys = true;
});
```

Provision the table using `GetCreateTableScript` with the same settings. Version 2 stores the original UTF-16 bytes in `SagaNameBytes VARBINARY(400)` and `SagaKeyBytes VARBINARY(500)`. These two columns form the primary key. The readable `SagaName` and `SagaKey` columns are computed. Lookups compare both binary columns directly. The pending index and optimistic version rules remain unchanged.

Run `await store.ValidateSchemaAsync(token)` on a configured `SqlServerSagaStateStore` for a read-only identity check. The store also checks its layout before first use. A missing or incompatible layout fails with SQL error 51066. The exact layout requires `ANSI_PADDING ON` on both binary columns and `IGNORE_DUP_KEY OFF` on the primary key. These settings prevent [trimming trailing zero bytes](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-ansi-padding-transact-sql) and [ignoring conflicting inserts](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-index-transact-sql). `EnsureCreated()` creates a missing table and checks an existing one. It never converts a legacy table. A connection factory must consistently target the same database.

On a representative copy, inspect the execution plan for a point lookup using `WHERE SagaNameBytes = CONVERT(VARBINARY(400), @name) AND SagaKeyBytes = CONVERT(VARBINARY(500), @key)`. Bind the parameters as `NVARCHAR(200)` and `NVARCHAR(250)` after checking lengths. Check for a primary-key seek with both values and no conversion of the indexed columns.

## Offline migration

Use a maintenance window and a separate version 2 table in the same database. Follow the [saga migration safeguards](../Late4dTrain.Route66.Sagas/README.md#migrating-existing-keys). The script copies every row and leaves the original table unchanged. Use a dedicated connection with permission to read the source, insert and read the destination, and add a table-level extended property. Use the same session for the mapping table, preview and copy.

```csharp
using Late4dTrain.Route66.Sagas.SqlServer;

var source = new SqlServerSagaStoreOptions();
var destination = new SqlServerSagaStoreOptions
{
    TableName = "Route66ExactSagas",
    UseExactKeys = true
};
var provision = SqlServerSagaStateStore.GetCreateTableScript(destination);
var createMap = SqlServerSagaMigration.CreateMappingTable;
var preview = SqlServerSagaMigration.GetScript(source, destination);
var copy = SqlServerSagaMigration.GetScript(source, destination, apply: true);
```

1. Back up and rehearse the migration. Pause all writers, receivers and resenders. Execute `provision` and then `createMap` as standalone batches. The temporary table `#Route66SagaKeys` lasts for this SQL session. If an API executes temporary table creation in a nested procedure, create the table from a top-level batch instead.
2. Supply exactly one row per source record in `#Route66SagaKeys(SagaName, OldKey, ExpectedVersion, NewKey)` using bound parameters or bulk copy. For an identity-only schema change with **no** key-format changes, use `INSERT INTO #Route66SagaKeys SELECT SagaName, SagaKey, [Version], SagaKey FROM dbo.Route66Sagas`. For temporal keys obtain the authoritative business timestamp and use the selected [key formatter](../Late4dTrain.Route66.Sagas/README.md#choosing-a-key-format). An old timestamp string cannot establish the original instant.
3. Execute `preview` to inspect active, terminal, destination and mapping counts. Missing or stale mappings, duplicate source mappings and target collisions must all be zero. The number of mappings must equal active plus terminal rows. Use an empty destination for the first run. Overlength identities fail with error 51067.
4. Execute `copy` outside any transaction. The batch locks both tables, checks the mapping again, copies the original versions, timestamps and every payload, then checks the count and the exact binary content. Wait for the entire batch to finish. The inventory result alone does not prove commit. Incomplete mappings fail with error 51069. A nonmatching destination fails with 51070. A successful copy marks the target with the `Route66SagaCopyCompleted` extended property. A repeat only verifies that the completed copy still matches, even after terminal records drain.
5. Compare counts and recovery behaviour before resuming. Set `UseExactKeys` and the new table name on every replica together. Never connect older clients to the new layout. Keep the source isolated for rollback before any new writes. After new writes, reconcile changes before switching back.

## Limits

Schema names allow up to 128 UTF-16 code units. Table names allow up to 118 to leave room for the generated index name. Names cannot end in a space.

The store checks the saga name (200 UTF-16 code units) and key (250) before every lookup, insert, update and delete. These limits keep the primary key within 900 bytes. An oversized value throws `InvalidOperationException` before opening a connection. The error gives the key length and limit without printing the key.

Each JSON field uses `NVARCHAR(MAX)`. Choose bounded correlation keys, and keep the state and outgoing messages small enough to load on each step.

## Consistency

- Each insert starts the `BIGINT` version counter at a random offset. This protects a new saga from stale writes when it reuses a deleted saga's key.
- Each update checks and increments the version, and each delete checks it. Duplicate inserts, invalid versions and stale writes raise `SagaConflictException`. An explicit `@@ROWCOUNT` check detects stale writes even when the session enables `SET NOCOUNT ON`.
- Completion and cancellation clear `State`. A row with null state and pending messages must stay until delivery succeeds. Deleting it manually loses those messages.
- SQL Server sets `CreatedAt` and `UpdatedAt` using `SYSUTCDATETIME()`. The resender computes its cutoff using the application's `TimeProvider`. Keep the clocks aligned to avoid early or late retries.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) searches pending rows by the exact saga name and checks `UnsentMessages` for the original delivery identity. The lookup also includes batches that lack `InputReceipt` and receipts containing JSON escapes. The runner reloads each candidate and checks ownership and the first pending message before replay.

The filtered index covers rows with pending messages. The [resender](../Late4dTrain.Route66.Sagas/README.md#consistency) processes up to 100 eligible sagas per sweep, oldest update first. On a full sweep, it tries to refresh `UpdatedAt` and `Version` for failed deliveries so later rows get a turn. Use these queries with the default table to inspect outstanding work and count active sagas separately.

```sql
SELECT [SagaName], [SagaKey], [UpdatedAt]
FROM [dbo].[Route66Sagas]
WHERE [UnsentMessages] IS NOT NULL
ORDER BY [UpdatedAt];

SELECT [SagaName], COUNT(*) AS Running, MIN([CreatedAt]) AS Oldest
FROM [dbo].[Route66Sagas]
WHERE [State] IS NOT NULL
GROUP BY [SagaName];
```

## Testing

The [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) covers local and integration runs. Set `ROUTE66_SQLSERVER_CONNECTION_STRING` only for a disposable database. The contract tests use `dbo.Route66Sagas` and the schema tests create additional schemas, tables and indexes. [Length validation tests](../Late4dTrain.Route66.Sagas.Tests/SqlServerSagaStoreLimitTests.cs) need no database.
