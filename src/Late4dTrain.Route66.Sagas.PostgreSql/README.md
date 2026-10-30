# Route66 PostgreSQL saga store

Keeps [saga](../Late4dTrain.Route66.Sagas/README.md) records in a PostgreSQL table: one row per saga, keyed by saga name and saga key. The state and the messages a step sent but hasn't sent yet, and the IDs of the messages it handled recently, are `jsonb` columns in the same row, so they are written together: a transactional outbox without a separate table. Every update and delete checks a version counter, so two messages for the same saga can't overwrite each other.

Built on `Npgsql` 8.0, the newest line that still supports .NET Standard 2.1.

## Usage

```csharp
options.UseSagas(sagas =>
{
    sagas.UsePostgreSqlStore(connectionString, postgreSql =>
    {
        postgreSql.Schema = "messaging";   // optional
        postgreSql.TableName = "sagas";    // optional
    }).EnsureCreated();                    // optional: create the table at startup
    sagas.Add<CheckoutSaga, CheckoutState>() /* … */;
});
```

| `PostgreSqlSagaStoreOptions` | Default | What it is |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Any Npgsql connection string |
| `Schema` | `public` | The table's schema |
| `TableName` | `route66_sagas` | The table |


From configuration instead: `sagas.UsePostgreSqlStore()`, without a connection string, reads `Route66:Sagas:PostgreSql`, which holds the options above and `EnsureCreated`. See [Configuration](../Late4dTrain.Route66.Sagas/README.md#configuration).

## The table

The table has to exist before the application handles messages. Either:
- call `EnsureCreated()` as above, and the store creates the schema (if missing), the table and its index when the application starts. The application's role needs permission to create them; or
- create them in your migrations: `PostgreSqlSagaStateStore.GetCreateTableScript(options)` returns the idempotent script `EnsureCreated()` runs (`CREATE SCHEMA IF NOT EXISTS`, `CREATE TABLE IF NOT EXISTS`, `CREATE INDEX IF NOT EXISTS`).

The table and its index:

```sql
CREATE TABLE IF NOT EXISTS "public"."route66_sagas" (
    saga_name varchar(200) NOT NULL,
    saga_key varchar(250) NOT NULL,
    state jsonb NULL,             -- NULL once the saga has finished but its last messages are unsent
    unsent_messages jsonb NULL,   -- NULL when there is nothing to send
    handled_message_ids jsonb NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);
CREATE INDEX IF NOT EXISTS "route66_sagas_unsent" ON "public"."route66_sagas" (updated_at) WHERE unsent_messages IS NOT NULL;
```

The partial index keeps the resender's search for unsent messages cheap: it only holds the rare rows with something to send.

## Limits

| Limit | Why | If exceeded |
|---|---|---|
| Saga names up to 200 characters | Matches the SQL Server store, so a saga can move between them | PostgreSQL rejects the insert (`value too long`) |
| Saga keys up to 250 characters | As above | As above |
| The JSON comes back reformatted | `jsonb` stores parsed JSON, not the original text: spacing and key order change, the values don't | Nothing; the saga engine only reads the values |
| State up to about 255 MB, and the same for a step's unsent messages | PostgreSQL's limit for a `jsonb` value | PostgreSQL rejects the write |
| The resender compares against the database server's clock | `updated_at` is set with `now()` | Clock differences up to `UnsentMessageResendInterval` only delay a resend |

The store opens a connection per operation and relies on Npgsql's connection pooling. It deliberately doesn't use `NpgsqlDataSource`: from a .NET Standard library, that type fails to load on .NET 8 and later.

## Testing

The contract tests in `Late4dTrain.Route66.Sagas.Tests` run against PostgreSQL when `ROUTE66_POSTGRESQL_CONNECTION_STRING` is set, and are skipped otherwise.
