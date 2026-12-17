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

## Provisioning and recovery

- To provision the outbox before startup, generate the SQL with `SqlServerOutboxStore.GetCreateTableScript(options)` in the `Late4dTrain.Route66.Outbox.SqlServer` namespace. Run the script in one transaction to retain the schema lock. Alternatively call `InitializeAsync(token)` on `IOutboxStore` with schema permissions. Provision business tables separately.
- Identifiers are quoted and checked before any connection opens. The schema and table joined by a dot must fit 125 UTF-16 code units to leave room in the receipt lock. Derived index names must fit 128 units.
- Initialization creates the table if needed and adds each missing filtered index under the schema lock. The names are `<TableName>_pending` and `<TableName>_completed`. A table you provision yourself must have the columns defined in the script. Existing rows and indexes are preserved. If an index already has the expected name, verify its definition and enabled state separately. On a large table, schedule index creation during a maintenance window to limit blocking.
- SQL Server uses transaction-owned application locks for initialization and individual receipts, checks row counts explicitly under `NOCOUNT`, and skips locked rows during cleanup. A receipt suppresses a duplicate only once committed.
- A pending batch also counts as committed. Ordered dispatch saves a cursor after each send. Lease and cursor checks fence stale workers, but a crash between sending and saving progress can repeat a message with its original ID. Cleanup never removes pending batches. Keep the hosted worker running and make consumers idempotent.

Give all replicas the same application `Source`, database, schema, table name and `For<T>()` selection. Keep these settings stable while receipts or pending batches are in use. Changing a table name directs the store to a different table and leaves receipts and pending batches in the original table.

See the [outbox guide](../Late4dTrain.Route66.Outbox/README.md) and [provider tests](../Late4dTrain.Route66.Outbox.Tests/README.md).
