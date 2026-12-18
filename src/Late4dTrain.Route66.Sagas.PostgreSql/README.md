# Route66 PostgreSQL saga store

`Late4dTrain.Route66.Sagas.PostgreSql` stores one [saga](../Late4dTrain.Route66.Sagas/README.md) per row. A single write saves the state, pending commands and events, and [duplicate detection keys](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery) in three `jsonb` columns. The primary key combines the saga name and correlation key.

## Usage

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Sagas.PostgreSql
```

The package includes the saga registration layer and database driver. Choose one store per service collection. All replicas of the application must use the same database, schema and table.

Import `Late4dTrain.Route66.DependencyInjection`. In the [saga quick start](../Late4dTrain.Route66.Sagas/README.md#quick-start), replace `sagas.UseInMemoryStore()` inside `UseSagas` with the following registration. Supply `connectionString` from application secrets.

```csharp
sagas.UsePostgreSqlStore(connectionString);
```

The console example builds a service provider without starting a host. For initial setup, add this line immediately after `services.BuildServiceProvider()`, before publishing any events.

```csharp
await provider.EnsureSagaStoreCreatedAsync();
```

With the .NET Generic Host, use `sagas.UsePostgreSqlStore(connectionString).EnsureCreated()` for automatic setup at startup. Start the host to run the background resender.

For [configuration binding](../../README.md#store-registration-and-configuration), pass `configuration.GetSection("Route66")` to `AddRoute66` and call `sagas.UsePostgreSqlStore()`. Supply `Route66__Sagas__Store__ConnectionString` privately. The `Route66:Sagas:Store` section accepts these settings.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required | Connects Npgsql to an existing database |
| `Schema` | `public` | Schema containing the table |
| `TableName` | `route66_sagas` | Table name and prefix for the partial index |
| `EnsureCreated` | `false` | Creates missing schema objects when the host starts |

You can also supply `Func<NpgsqlConnection>` or `Func<IServiceProvider, NpgsqlConnection>`, for example `sagas.UsePostgreSqlStore(() => new NpgsqlConnection(connectionString))`. Return a fresh connection for each call. The store opens it if needed and disposes it even after a failed open. Resolve only singleton dependencies in a DI-aware factory. Choose a factory or a connection string. Both forms take store settings from code.

## The table

Create the database first. Automatic setup requires permission to create schemas, tables and indexes. To choose a schema in code, use `sagas.UsePostgreSqlStore(connectionString, postgres => postgres.Schema = "messaging")`.

To provision the table separately, run the script returned by `PostgreSqlSagaStateStore.GetCreateTableScript(options)` from `Late4dTrain.Route66.Sagas.PostgreSql` with the same options as the application. The script leaves existing definitions in place. It quotes identifiers, so preserve case when referring to the objects. With the defaults it creates the following objects.

```sql
CREATE SCHEMA IF NOT EXISTS "public";
CREATE TABLE IF NOT EXISTS "public"."route66_sagas" (
    saga_name varchar(200) NOT NULL,
    saga_key varchar(250) NOT NULL,
    state jsonb NULL,
    unsent_messages jsonb NULL,
    handled_message_ids jsonb NULL,
    maintenance_ticks bigint NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);
CREATE INDEX IF NOT EXISTS "route66_sagas_unsent" ON "public"."route66_sagas" (updated_at)
WHERE unsent_messages IS NOT NULL;
CREATE INDEX IF NOT EXISTS "route66_sagas_work" ON "public"."route66_sagas" (saga_name COLLATE "C", saga_key COLLATE "C")
WHERE unsent_messages IS NOT NULL OR maintenance_ticks IS NOT NULL;
CREATE INDEX IF NOT EXISTS "route66_sagas_due" ON "public"."route66_sagas" (saga_name, maintenance_ticks)
WHERE maintenance_ticks IS NOT NULL;
```

The partial due index supports [deadline and completion marker sweeps](../Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers). The engine writes UTC ticks atomically with the JSON and version so that fractional milliseconds survive storage.

## Limits

Schema names allow up to 63 UTF-8 bytes. Table names allow up to 56 to leave space for the generated `_unsent` index suffix.

- The provider allows 200 characters for a saga name and 250 for a key on insert. A supplementary Unicode character counts once. Excess spaces count too. [PostgreSQL can silently truncate them](https://www.postgresql.org/docs/current/datatype-character.html), so the provider throws `InvalidOperationException` before opening a connection for an oversized insert. This guard also applies to custom tables with wider columns.
- `jsonb` can change whitespace and object key order when the store reads data back. Compare parsed values in tests. A JSON string containing `\u0000` cannot be stored in these columns.
- Keep the state and outgoing messages small enough to load on each step. Every update replaces all three JSON values.

## Consistency

Use deterministic `varchar` or `text` collations for both identity columns. A nondeterministic collation can equate distinct keys. On PostgreSQL 12 and later, run `await store.ValidateKeyComparisonAsync(token)` on a provisioned `PostgreSqlSagaStateStore` as a read-only deployment check. It checks the column types, minimum lengths and collations and throws `InvalidOperationException` on incompatibility. Keep the standard composite primary key.

- Each insert starts the `bigint` version counter at a random offset. This protects a new saga from stale writes when it reuses a deleted saga's key.
- Each update checks and increments the version, and each delete checks it. Duplicate inserts, invalid versions and stale writes raise `SagaConflictException`.
- Completion and cancellation clear `state`. A row with null state and pending messages must stay until delivery succeeds. Deleting it manually loses those messages.
- PostgreSQL sets `created_at` and `updated_at` using `now()`. The resender computes its cutoff using the application's `TimeProvider`. Keep the clocks aligned to avoid early or late retries.

## Operating it

[Duplicate recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) examines pending rows for the exact saga name. PostgreSQL compares the first envelope's `InputReceipt` in `unsent_messages` using the `C` collation. The receipt must be a JSON string and match exactly. This avoids reloading a saga when only a message body or a later envelope contains the receipt.

The [resender](../Late4dTrain.Route66.Sagas/README.md#bounded-scans-and-inspection) uses the `C` collation to seek by exact name and key. The partial `_work` index covers records with pending messages or maintenance. Each pass retains its `updated_at` cutoff and advances beyond blocked or failed records. Use these queries with the default table to check the backlog and inspect active checkout sagas.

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
