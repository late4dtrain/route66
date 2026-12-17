# Route66 SQL Server saga store

`Late4dTrain.Route66.Sagas.SqlServer` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per row. A single write saves the JSON state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery). The primary key combines the saga name and correlation key.

## Usage

```sh
dotnet add package Late4dTrain.Route66.Sagas.SqlServer
```

The package includes the saga registration layer and database driver. Move the selected provider settings and environment keys to `Route66:Sagas:Store`. Choose only one store per service collection. Keep existing object names to reuse stored data.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UseSqlServerStore(connectionString, sql =>
{
    sql.Schema = "messaging";
    sql.TableName = "Sagas";
}).EnsureCreated();
```

For [configuration binding](../Late4dTrain.Route66.Sagas/README.md#configuration), pass the `Route66` section to `AddRoute66` and call `sagas.UseSqlServerStore()`. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects `Microsoft.Data.SqlClient` to an existing database |
| `Schema` | `dbo` | Schema containing the table |
| `TableName` | `Route66Sagas` | Table name and basis for the constraint and index names |
| `EnsureCreated` | `false` | Creates missing schema objects when the host starts |

You can also supply `Func<SqlConnection>` or `Func<IServiceProvider, SqlConnection>`, for example `sagas.UseSqlServerStore(() => new SqlConnection(connectionString))`. Return a fresh connection for each call. The store opens it if needed and disposes it even after a failed open. Resolve only singleton dependencies in a DI-aware factory. Choose a factory or a connection string. Both forms take store settings from code.

## The table

`EnsureCreated()` registers a hosted service. Without a Generic Host, call `await provider.EnsureSagaStoreCreatedAsync()` before dispatch. Both approaches need permission to create schemas, tables and indexes.

For migrations, use `SqlServerSagaStateStore.GetCreateTableScript(options)` from `Late4dTrain.Route66.Sagas.SqlServer` with the same options as the application. The script checks for missing objects and leaves existing definitions in place. After provisioning, the store uses `SELECT`, `INSERT`, `UPDATE` and `DELETE`.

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

## Limits

Schema names allow up to 128 UTF-16 code units. Table names allow up to 118 to leave room for the generated index name. Names cannot end in a space.

The store checks the saga name (200 UTF-16 code units) and key (250) before every lookup, insert, update and delete. These limits keep the primary key within 900 bytes. An oversized value throws `InvalidOperationException` before opening a connection. The error gives the key length and limit without printing the key.

Each JSON field uses `NVARCHAR(MAX)`. Choose bounded correlation keys, and keep the state and outgoing messages small enough to load on each step.

## Consistency

- Each insert starts the `BIGINT` version counter at a random offset. This protects a new saga from stale writes when it reuses a deleted saga's key. Existing rows need no migration.
- Each update checks and increments the version, and each delete checks it. Duplicate inserts, invalid versions and stale writes raise `SagaConflictException`. An explicit `@@ROWCOUNT` check detects stale writes even when the session enables `SET NOCOUNT ON`.
- Completion and cancellation clear `State`. A row with null state and pending messages must stay until delivery succeeds. Deleting it manually loses those messages.
- SQL Server sets `CreatedAt` and `UpdatedAt` using `SYSUTCDATETIME()`. The resender computes its cutoff using the application's `TimeProvider`. Keep the clocks aligned to avoid early or late retries.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) searches pending rows by the exact saga name and checks `UnsentMessages` for the original delivery identity. The lookup also includes older batches that lack `InputReceipt`. The existing JSON column needs no migration.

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
