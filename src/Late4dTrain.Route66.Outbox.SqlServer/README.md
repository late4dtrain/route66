# Route66 SQL Server outbox

Install `Late4dTrain.Route66.Outbox.SqlServer` in the receiving application. It brings the outbox runtime, Microsoft DI registration and `Microsoft.Data.SqlClient`. Use this provider to commit a receipt, business writes and buffered sends or publishes in one transaction. Dispatch after commit is at least once.

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Outbox.SqlServer
```

## Register the store

Import `Late4dTrain.Route66.DependencyInjection` and `Microsoft.Extensions.Configuration`. Supply the `Orders` connection string privately.

Register an incoming `PlaceOrder` handler and one outgoing route for `OrderPlaced`. The [Direct example](../Late4dTrain.Route66.Outbox/README.md#postgresql-example) shows both registrations. Route66 checks the outgoing route before buffering the event, so a missing route causes the transaction to roll back.

```csharp
var orders = configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Configure the Orders database.");

services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UseSqlServerStore(orders).EnsureCreated();
    });
});
```

For configuration binding, pass `configuration.GetSection("Route66")` to `AddRoute66`, call `outbox.UseSqlServerStore()` and supply `Route66__Outbox__Store__ConnectionString` privately. The provider reads these settings under `Route66:Outbox:Store`. An optional callback overrides the bound values before validation.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required when binding | Connect to an existing SQL Server database |
| `Schema` | `dbo` | Existing schema containing the table |
| `TableName` | `route66_outbox` | Receipt table and prefix for its indexes |
| `ReservationDomain` | Automatic | Optional stable database label for [nested deliveries](../../README.md#nested-deliveries-and-reservations) through aliases or factories |
| `EnsureCreated` | `false` | Provision on first use or maintenance |

Alternatively, supply a factory to `UseSqlServerStore`. A `Func<DbConnection>` or `Func<IServiceProvider, DbConnection>` must return a fresh `Microsoft.Data.SqlClient.SqlConnection` on every call. Route66 opens it when necessary and disposes it even on failure or cancellation. Use singleton dependencies from the service provider. An explicit connection string or factory uses code-based settings. Choose only one source for connections.

## Enlist a business write

Inject `IOutboxSession` from `Late4dTrain.Route66.Outbox` into the handler. Use both session properties inside `HandleAsync` for every participating operation. This example assumes an application-owned `orders` table with an integer key.

```csharp
await using var command = session.Connection.CreateCommand();
command.Transaction = session.Transaction;
command.CommandText = "INSERT INTO orders (id) VALUES (@id)";
var id = command.CreateParameter();
id.ParameterName = "@id";
id.Value = context.Message.Id;
command.Parameters.Add(id);
await command.ExecuteNonQueryAsync(token);
await context.PublishAsync(new OrderPlaced(context.Message.Id), token);
```

Route66 commits after the ordinary handlers succeed. Failure or cancellation before commit rolls back the reservation and enlisted writes. Await every operation and leave transaction control and disposal to Route66. An independent saga transaction or inline Direct call may need a second connection even though broker payload deserialization runs outside the receipt transaction.

## Publishing from an application transaction

Set a stable `routes.Source` before `UseOutbox`. Set `outbox.EnableProducers = true` alongside the handler configuration above, or use `outbox.ProducerOnly = true` without handler filters to run only producers and the dispatch worker.

For a Route66-owned transaction, call `IProducerOutbox.ExecuteAsync` and use `writer.GetRequired<IOutboxSession>()` for business writes inside its callback. If the application already owns an active `SqlTransaction`, use the same open connection for the callback and the reservation.

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
var staged = await producer.StageAsync(transaction, submissionId, fingerprint, async (writer, ct) =>
{
    await SaveOrderAsync(writer.GetRequired<IOutboxSession>(), order, ct);
    await writer.PublishAsync(new OrderPlaced(order.Id), ct);
    await writer.ScheduleSendAsync(new CheckPayment(order.Id), TimeSpan.FromHours(1), ct);
}, token);
await transaction.CommitAsync(token);
```

`StageAsync` uses the caller's transaction and returns `Staged`. It never opens a second connection or dispatches the batch. On any staging failure, including `ProducerConflictException`, roll back and dispose the transaction before looking up `producer.FindAsync(submissionId, fingerprint, token)`. Check the same operation after an uncertain commit. Keep both identifiers stable across retries. Only a running worker or a manual `OutboxDispatcher.DrainAsync` call delivers staged messages after commit.

Provision the table before opening a borrowed transaction, even with `EnsureCreated()`. Use the same data source and explicit initial catalog for both connections. A connection factory must target a single database. Call `IOutboxStore.InitializeAsync` on the registered factory-based store before borrowing so it can verify the database without another pool checkout.

## Provisioning and recovery

The initial table includes a nullable `attempt_data` column for [renewable leases](../Late4dTrain.Route66.Outbox/README.md#renewable-leases). Provision the complete definition before enabling workers. Setup validates the columns on an existing table and does not migrate older development layouts. A renewal checks the current cursor and unexpired lease using database time. A replacement claim preserves the previous marker until the worker reconciles the attempt.

Use [bounded worker cleanup](../../README.md#receipt-cleanup) to catch up expired Outbox receipts. Watch the oldest expired age alongside blocking, deadlocks and transaction log growth. Reduce `Cleanup.PageSize` if a single delete delays claims or checkpoints. Retain the existing schema and verify the query plan against your owner and retention distribution before adding an index.

The initial table includes the operation ledger, parent identity, pending child count and due time. Repeating initialization checks that the required columns exist and creates any missing indexes. It leaves the table definition, pending messages and saved cursors intact. If the configured table lacks a required column, initialization fails.

The pending index covers immediate batches and scheduled rows through `available_at_ms`. The original UTC due time rounds up to a millisecond and stays fixed on retries. Cancellation or successful dispatch clears the child's payload and updates its parent in one transaction. Parent retention starts once the immediate batch and every child are terminal.

Run provisioning under a deployment identity that can create the table and its indexes. Leave `EnsureCreated` off in the application after provisioning. The [backlog observation](../Late4dTrain.Route66.Outbox/README.md#monitoring-and-test-stores) only reads the configured owner's rows with `SELECT` permission on the outbox table. It uses the same database clock as claims. The regular dispatcher still needs its existing write permissions. Treat table access as sensitive because it can expose message bodies even though the aggregate returns only counts and timestamps.

With [quarantine enabled](../Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume), a conditional update checks the current lease and cursor, saves `recovery_data` and sets `quarantine_revision` when the budget is spent. Quarantined rows have no availability time and remain outside the pending and cleanup indexes. A conditional resume restores eligibility. A recovered child keeps a payload-free audit row until retention.

- To provision the outbox before startup, generate the SQL with `SqlServerOutboxStore.GetCreateTableScript(options)` in the `Late4dTrain.Route66.Outbox.SqlServer` namespace. Run the script in one transaction to retain the schema lock. Alternatively call `InitializeAsync(token)` on `IOutboxStore` with schema permissions. Provision business tables separately.
- Identifiers are quoted and checked before any connection opens. The schema and table joined by a dot must fit 125 UTF-16 code units to leave room in the receipt lock. Derived index names must fit 128 units.
- The filtered indexes are `<TableName>_pending`, `<TableName>_completed` and `<TableName>_parked`. The last covers owner and receipt IDs for quarantined rows. If you provision them yourself, verify their definitions and enabled state separately.
- SQL Server uses transaction-owned application locks for initialization and individual receipts, checks row counts explicitly under `NOCOUNT`, and skips locked rows during cleanup. A receipt suppresses a duplicate only once committed.
- A pending batch also counts as committed. Ordered dispatch saves a cursor after each send. Lease and cursor checks fence stale workers, but a crash between sending and saving progress can repeat a message with its original ID. Cleanup never removes pending batches. Keep the hosted worker running and make consumers idempotent.

Give all replicas the same application `Source`, database, schema, table name and [handler and endpoint selections](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers). Keep these settings stable while receipts or pending batches are in use. Changing a table name directs the store to a different table and leaves receipts and pending batches in the original table.

See the [outbox guide](../Late4dTrain.Route66.Outbox/README.md) and [provider tests](../Late4dTrain.Route66.Outbox.Tests/README.md).
