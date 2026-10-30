# Route66 SQL Server saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in a SQL Server table: one row per saga, keyed by saga name and saga key. The state and the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently, are JSON columns in the same row, so they are written together: a transactional outbox without a separate table. Every update and delete checks a version counter, so two messages for the same saga can't overwrite each other.

Built on `Microsoft.Data.SqlClient` 5.2.3, the newest line that still supports .NET Standard 2.1. SqlClient 5 encrypts by default, so a development server with a self-signed certificate needs `TrustServerCertificate=true` (or `Encrypt=false`) in the connection string — the most common first-run failure.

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

Both names come from `TableName`, not from the schema: with `TableName = "Sagas"` they are `PK_Sagas` and `IX_Sagas_Unsent`.

The table and its index, with the defaults:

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
| Saga names up to 200 characters | Together with keys, the primary key stays within SQL Server's 900-byte limit for a clustered index | `InvalidOperationException`, before any database call |
| Saga keys up to 250 characters | As above | `InvalidOperationException`, before any database call |
| State, unsent messages and handled IDs up to 2 GB each | `NVARCHAR(MAX)` | SQL Server rejects the write |
| The resender compares against the database server's clock | `UpdatedAt` is set with `SYSUTCDATETIME()` | Clock differences up to `UnsentMessageResendInterval` only delay a resend |

**Over-long names and keys are refused, not cut.** The columns are as wide as a clustered primary key allows, so they can't be made longer, and SqlClient would silently truncate a longer value to fit. That would make two sagas whose keys share their first 250 characters one row, the second one's step reading and overwriting the first one's state. So every operation checks the lengths first, and throws `InvalidOperationException` (`The checkout saga can't be stored in SQL Server: its key is 260 characters, but the SagaKey column holds at most 250.`) without connecting. The message gives the lengths and never the key, which may be a business identifier. Reading counts too: a lookup with an over-long key throws rather than returning nothing.

The exception is thrown on every delivery of the message, so a broker eventually dead-letters it. If keys come from anywhere you don't control, shorten or hash them to fit before using them as saga keys.

## Consistency

Each call opens its own connection, runs one statement, and closes it; SqlClient's pooling makes that cheap. There is no transaction across calls and none is needed, because a saga's state, its unsent messages and its handled IDs are columns of one row, written by one statement.

- **Isolation:** the connection's default, read committed. Nothing is held between calls.
- **Conflicts:** an update or delete whose `WHERE … AND [Version] = @Version` matches no row raises `SagaConflictException`; so does an insert that hits the primary key (errors 2627 and 2601), and a version column that can't be parsed.
- **Ambient transactions:** a `TransactionScope` around a dispatch enlists these connections like any others. Route66 neither opens nor suppresses one.
- **Timestamps:** `CreatedAt` and `UpdatedAt` come from `SYSUTCDATETIME()` on the server, so application clock skew doesn't affect the resender.

## Operating it

The resender's query, and the reason for the filtered index, is:

```sql
SELECT TOP (100) [SagaName], [SagaKey] FROM [dbo].[Route66Sagas]
WHERE [UnsentMessages] IS NOT NULL AND [UpdatedAt] < @ChangedBefore ORDER BY [UpdatedAt];
```

Useful by hand:

```sql
-- One saga.
SELECT * FROM [dbo].[Route66Sagas] WHERE [SagaName] = 'checkout' AND [SagaKey] = '<key>';

-- Sagas whose messages haven't gone out: should be empty or briefly non-empty.
SELECT [SagaName], [SagaKey], [UpdatedAt] FROM [dbo].[Route66Sagas] WHERE [UnsentMessages] IS NOT NULL ORDER BY [UpdatedAt];

-- How many of each saga are running, and the oldest.
SELECT [SagaName], COUNT(*) AS Running, MIN([CreatedAt]) AS Oldest FROM [dbo].[Route66Sagas] GROUP BY [SagaName];
```

Deleting a row ends that saga: later messages for it are ignored as "no saga running", and any unsent messages in the row are lost. A row whose `UnsentMessages` never clears is usually a message type that was renamed or moved — see [Consistency](../Late4dTrain.Route66.Sagas/README.md#consistency).

**Permissions.** `EnsureCreated()` runs one batch that may `CREATE SCHEMA`, `CREATE TABLE` and `CREATE INDEX`, so its login needs those rights. Afterwards the application only needs `SELECT`, `INSERT`, `UPDATE` and `DELETE` on the table, which is what a production login should have.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against SQL Server when `ROUTE66_SQLSERVER_CONNECTION_STRING` names a database the tests can create schemas and tables in, and are skipped otherwise.
