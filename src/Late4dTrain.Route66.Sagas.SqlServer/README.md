# Route66 SQL Server saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) state in a SQL Server table: one row per saga, keyed by saga name and saga key, with the state as JSON. Every update and delete checks a version counter, so two messages for the same saga can't overwrite each other.

Built on `Microsoft.Data.SqlClient` 5.2, the newest line that still supports .NET Standard 2.1.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UseSqlServerStore(connectionString, sqlServer =>
    {
        sqlServer.Schema = "messaging";   // optional
        sqlServer.TableName = "Sagas";    // optional
    });
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `SqlServerSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Any `Microsoft.Data.SqlClient` connection string |
| `Schema` | `dbo` | The table's schema |
| `TableName` | `Route66Sagas` | The table |

## The table

Create the table before the application runs. `SqlServerSagaStateStore.GetCreateTableScript(options)` returns an idempotent script (`IF OBJECT_ID … IS NULL CREATE TABLE …`) for your migrations:

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaName] NVARCHAR(200) NOT NULL,
    [SagaKey] NVARCHAR(250) NOT NULL,
    [State] NVARCHAR(MAX) NOT NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaName], [SagaKey])
);
```

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| Saga names up to 200 characters | Together with keys, the primary key stays within SQL Server's 900-byte limit for a clustered index | SQL Server rejects the insert with a truncation error |
| Saga keys up to 250 characters | As above | As above |
| State up to 2 GB | `NVARCHAR(MAX)` | SQL Server rejects the write |

The store opens a connection per operation and relies on SqlClient's connection pooling.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against SQL Server when `ROUTE66_SQLSERVER_CONNECTION_STRING` names a database the tests can create the table in, and are skipped otherwise.
