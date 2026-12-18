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
| `EnsureCreated` | `false` | Creates missing schema objects when the host starts |

You can also supply `Func<SqlConnection>` or `Func<IServiceProvider, SqlConnection>`, for example `sagas.UseSqlServerStore(() => new SqlConnection(connectionString))`. Return a fresh connection for each call. The store opens it if needed and disposes it even after a failed open. Resolve only singleton dependencies in a DI-aware factory. Choose a factory or a connection string. Both forms take store settings from code.

## The table

Create the database first. Duplicate recovery uses `OPENJSON`, which requires SQL Server 2016 or later with database compatibility level 130 or higher. Automatic setup requires permission to create schemas, tables and indexes. To choose a schema in code, use `sagas.UseSqlServerStore(connectionString, sql => sql.Schema = "messaging")`.

To provision the table separately, run the script returned by `SqlServerSagaStateStore.GetCreateTableScript(options)` from `Late4dTrain.Route66.Sagas.SqlServer` with the same options as the application. The script checks for missing objects and leaves existing definitions in place. After provisioning, the store uses `SELECT`, `INSERT`, `UPDATE` and `DELETE`.

The default schema and table yield this structure, shown without the existence checks.

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaNameBytes] VARBINARY(400) NOT NULL,
    [SagaKeyBytes] VARBINARY(500) NOT NULL,
    [SagaName] AS CONVERT(NVARCHAR(200), [SagaNameBytes]),
    [SagaKey] AS CONVERT(NVARCHAR(250), [SagaKeyBytes]),
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [MaintenanceTicks] BIGINT NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes])
);
CREATE INDEX [IX_Route66Sagas_Unsent] ON [dbo].[Route66Sagas] ([UpdatedAt])
WHERE [UnsentMessages] IS NOT NULL;
CREATE INDEX [IX_Route66Sagas_Due] ON [dbo].[Route66Sagas] ([SagaNameBytes], [MaintenanceTicks])
WHERE [MaintenanceTicks] IS NOT NULL;
```

The filtered due index supports [deadline and completion marker sweeps](../Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers). The nullable UTC tick value is saved in the same conditional write as the engine metadata. A lease claim advances the row version.

## Exact keys

The primary key stores the original UTF-16 bytes of the saga name and key. This keeps `AbC`, `abc` and `abc ` distinct even in a case-insensitive database. Operators can read the computed `SagaName` and `SagaKey` columns. Use `SagaNameBytes` and `SagaKeyBytes` for exact comparisons and grouping.

Use `await store.ValidateSchemaAsync(token)` on a configured `SqlServerSagaStateStore` to check the identity columns and primary key without changing data. The store runs this check before first use and during provisioning. An absent or invalid identity layout fails with SQL error 51066. Keep `ANSI_PADDING ON` on both binary columns and `IGNORE_DUP_KEY OFF` on the primary key. These settings prevent [trimming trailing zero bytes](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-ansi-padding-transact-sql) and [ignoring conflicting inserts](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-index-transact-sql). Each connection factory must consistently target the same database.

For indexed point lookups, bind the parameters as `NVARCHAR(200)` and `NVARCHAR(250)` after checking their lengths. Compare `SagaNameBytes = CONVERT(VARBINARY(400), @name) AND SagaKeyBytes = CONVERT(VARBINARY(500), @key)` so SQL Server can seek by both primary key columns.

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

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) searches pending rows by the exact saga name and the first pending message's `InputReceipt`. The lookup decodes JSON escapes and ignores unrelated matches in payloads or later messages. The runner reloads each candidate and checks ownership before replay.

The [resender](../Late4dTrain.Route66.Sagas/README.md#bounded-scans-and-inspection) seeks by `SagaNameBytes` and `SagaKeyBytes` in primary-key order and retains the `UpdatedAt` cutoff throughout a pass. It skips keys with odd byte counts because they cannot represent complete UTF-16 code units. Blocked and failed records no longer require timestamp refresh to reach later keys. Use these queries with the default table to inspect outstanding work and count active sagas separately.

```sql
SELECT [SagaName], [SagaKey], [UpdatedAt]
FROM [dbo].[Route66Sagas]
WHERE [UnsentMessages] IS NOT NULL
ORDER BY [UpdatedAt];

SELECT CONVERT(NVARCHAR(200), [SagaNameBytes]) AS [SagaName], COUNT(*) AS Running, MIN([CreatedAt]) AS Oldest
FROM [dbo].[Route66Sagas]
WHERE [State] IS NOT NULL
GROUP BY [SagaNameBytes];
```

## Testing

The [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) covers local and integration runs. Set `ROUTE66_SQLSERVER_CONNECTION_STRING` only for a disposable database. The contract tests use `dbo.Route66Sagas` and the schema tests create additional schemas, tables and indexes. [Length validation tests](../Late4dTrain.Route66.Sagas.Tests/SqlServerSagaStoreLimitTests.cs) need no database.
