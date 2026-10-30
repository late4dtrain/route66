# Route66 SQL Server saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in a SQL Server table: one row per saga, keyed by saga name and saga key. The state and the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently, are JSON columns in the same row, so they are written together: a transactional outbox without a separate table. Every update and delete checks a version counter, so two messages for the same saga can't overwrite each other.

Built on `Microsoft.Data.SqlClient` 5.2, the newest line that still supports .NET Standard 2.1.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UseSqlServerStore(connectionString, sqlServer =>
    {
        sqlServer.Schema = "messaging";   // optional
        sqlServer.TableName = "Sagas";    // optional
    }).EnsureCreated();                   // optional: create the table at startup
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `SqlServerSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Any `Microsoft.Data.SqlClient` connection string |
| `Schema` | `dbo` | The table's schema |
| `TableName` | `Route66Sagas` | The table |


From configuration instead: `sagas.UseSqlServerStore()`, without a connection string, reads `Route66:Sagas:SqlServer`, which holds the options above and `EnsureCreated`. See [Configuration](../Late4dTrain.Route66.Sagas/README.md#configuration).

## The table

The table has to exist before the application handles messages. Either:
- call `EnsureCreated()` as above, and the store creates the schema (if it isn't `dbo` and is missing), the table and its index when the application starts. The application's login needs permission to create them; or
- create them in your migrations: `SqlServerSagaStateStore.GetCreateTableScript(options)` returns the idempotent script `EnsureCreated()` runs (`IF SCHEMA_ID … IS NULL`, `IF OBJECT_ID … IS NULL CREATE TABLE …`, `IF NOT EXISTS … CREATE INDEX …`).

The table and its index:

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaName] NVARCHAR(200) NOT NULL,
    [SagaKey] NVARCHAR(250) NOT NULL,
    [State] NVARCHAR(MAX) NULL,           -- NULL once the saga has finished but its last messages are unsent
    [UnsentMessages] NVARCHAR(MAX) NULL,  -- NULL when there is nothing to send
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaName], [SagaKey])
);
CREATE INDEX [IX_Route66Sagas_Unsent] ON [dbo].[Route66Sagas] ([UpdatedAt]) WHERE [UnsentMessages] IS NOT NULL;
```

The filtered index keeps the resender's search for unsent messages cheap: it only holds the rare rows with something to send.

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| Saga names up to 200 characters | Together with keys, the primary key stays within SQL Server's 900-byte limit for a clustered index | SQL Server rejects the insert with a truncation error |
| Saga keys up to 250 characters | As above | As above |
| State up to 2 GB, and the same for a step's unsent messages | `NVARCHAR(MAX)` | SQL Server rejects the write |
| The resender compares against the database server's clock | `UpdatedAt` is set with `SYSUTCDATETIME()` | Clock differences up to `UnsentMessageResendInterval` only delay a resend |

The store opens a connection per operation and relies on SqlClient's connection pooling.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against SQL Server when `ROUTE66_SQLSERVER_CONNECTION_STRING` names a database the tests can create schemas and tables in, and are skipped otherwise.
