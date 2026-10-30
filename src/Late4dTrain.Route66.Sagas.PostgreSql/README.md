# Route66 PostgreSQL saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) state in a PostgreSQL table: one row per saga, keyed by saga name and saga key, with the state as `jsonb`. Every update and delete checks a version counter, so two messages for the same saga can't overwrite each other.

Built on `Npgsql` 8.0, the newest line that still supports .NET Standard 2.1.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UsePostgreSqlStore(connectionString, postgreSql =>
    {
        postgreSql.Schema = "messaging";   // optional
        postgreSql.TableName = "sagas";    // optional
    });
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `PostgreSqlSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Any Npgsql connection string |
| `Schema` | `public` | The table's schema |
| `TableName` | `route66_sagas` | The table |

## The table

Create the table before the application runs. `PostgreSqlSagaStateStore.GetCreateTableScript(options)` returns an idempotent script for your migrations:

```sql
CREATE TABLE IF NOT EXISTS "public"."route66_sagas" (
    saga_name varchar(200) NOT NULL,
    saga_key varchar(250) NOT NULL,
    state jsonb NOT NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);
```

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| Saga names up to 200 characters | Matches the SQL Server store, so a saga can move between them | PostgreSQL rejects the insert (`value too long`) |
| Saga keys up to 250 characters | As above | As above |
| The JSON comes back reformatted | `jsonb` stores parsed JSON, not the original text: spacing and key order change, the values don't | Nothing; the saga engine only reads the values |
| State up to about 255 MB | PostgreSQL's limit for a `jsonb` value | PostgreSQL rejects the write |

The store opens a connection per operation and relies on Npgsql's connection pooling. It deliberately doesn't use `NpgsqlDataSource`: from a .NET Standard library, that type fails to load on .NET 8 and later.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against PostgreSQL when `ROUTE66_POSTGRESQL_CONNECTION_STRING` is set, and are skipped otherwise.
