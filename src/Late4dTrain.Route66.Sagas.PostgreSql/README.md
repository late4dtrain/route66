# Route66 PostgreSQL saga store

`Late4dTrain.Route66.Sagas.PostgreSql` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per row. A single write saves the state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery) in three `jsonb` columns. The primary key combines the saga name and correlation key.

## Usage

```sh
dotnet add package Late4dTrain.Route66.Sagas.PostgreSql
```

The package includes the saga registration layer and database driver. Move the selected provider settings and environment keys to `Route66:Sagas:Store`. Choose only one store per service collection. Keep existing object names to reuse stored data.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UsePostgreSqlStore(connectionString, postgres =>
{
    postgres.Schema = "messaging";
    postgres.TableName = "sagas";
}).EnsureCreated();
```

For [configuration binding](../Late4dTrain.Route66.Sagas/README.md#configuration), pass the `Route66` section to `AddRoute66` and call `sagas.UsePostgreSqlStore()`. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects Npgsql to an existing database |
| `Schema` | `public` | Schema containing the table |
| `TableName` | `route66_sagas` | Table name and prefix for the partial index |
| `EnsureCreated` | `false` | Creates missing schema objects when the host starts |

You can also supply `Func<NpgsqlConnection>` or `Func<IServiceProvider, NpgsqlConnection>`, for example `sagas.UsePostgreSqlStore(() => new NpgsqlConnection(connectionString))`. Return a fresh connection for each call. The store opens it if needed and disposes it even after a failed open. Resolve only singleton dependencies in a DI-aware factory. Choose a factory or a connection string. Both forms take store settings from code.

## The table

`EnsureCreated()` registers a hosted service. Without a Generic Host, call `await provider.EnsureSagaStoreCreatedAsync()` before dispatch. Both approaches need permission to create schemas, tables and indexes.

For migrations, use `PostgreSqlSagaStateStore.GetCreateTableScript(options)` from `Late4dTrain.Route66.Sagas.PostgreSql` with the same options as the application. The generated script leaves existing definitions in place. It quotes identifiers, so preserve case in custom migrations. With the defaults it creates the following objects.

```sql
CREATE SCHEMA IF NOT EXISTS "public";
CREATE TABLE IF NOT EXISTS "public"."route66_sagas" (
    saga_name varchar(200) NOT NULL,
    saga_key varchar(250) NOT NULL,
    state jsonb NULL,
    unsent_messages jsonb NULL,
    handled_message_ids jsonb NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);
CREATE INDEX IF NOT EXISTS "route66_sagas_unsent" ON "public"."route66_sagas" (updated_at)
WHERE unsent_messages IS NOT NULL;
```

## Limits

Schema names allow up to 63 UTF-8 bytes. Table names allow up to 56 to leave space for the generated `_unsent` index suffix.

- The table allows 200 characters for a saga name and 250 for a key. PostgreSQL enforces these limits on insert.
- `jsonb` can change whitespace and object key order when the store reads data back. Compare parsed values in tests. A JSON string containing `\u0000` cannot be stored in these columns.
- Keep the state and outgoing messages small enough to load on each step. Every update replaces all three JSON values.

## Consistency

- Each insert starts the `bigint` version counter at a random offset. This protects a new saga from stale writes when it reuses a deleted saga's key. Existing rows need no migration.
- Each update checks and increments the version, and each delete checks it. Duplicate inserts, invalid versions and stale writes raise `SagaConflictException`.
- Completion and cancellation clear `state`. A row with null state and pending messages must stay until delivery succeeds. Deleting it manually loses those messages.
- PostgreSQL sets `created_at` and `updated_at` using `now()`. The resender computes its cutoff using the application's `TimeProvider`. Keep the clocks aligned to avoid early or late retries.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) searches pending rows by the exact saga name. It checks the `InputReceipt` property in `unsent_messages` to recognize older batches even when `jsonb` reorders the fields. The existing column needs no migration.

The partial index covers rows with pending messages. The [resender](../Late4dTrain.Route66.Sagas/README.md#consistency) processes up to 100 eligible sagas per sweep, oldest update first. On a full sweep, it tries to refresh `updated_at` and `version` for failed deliveries so later rows get a turn. Use these queries with the default table to check the backlog and inspect active checkout sagas.

```sql
SELECT saga_name, saga_key, updated_at
FROM public.route66_sagas
WHERE unsent_messages IS NOT NULL
ORDER BY updated_at;

SELECT saga_key, state->>'Total' AS total
FROM public.route66_sagas
WHERE saga_name = 'checkout' AND state IS NOT NULL;
```

## Testing

Follow the [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) to opt in with `ROUTE66_POSTGRESQL_CONNECTION_STRING`. Use a disposable database. The contract tests use `public.route66_sagas` and the schema tests create additional schemas, tables and indexes.
