# Route66 SQL Server inbox

Install `Late4dTrain.Route66.Inbox.SqlServer` in the receiving application. It brings the inbox runtime, Microsoft DI registration and `Microsoft.Data.SqlClient`. Use this provider to commit a receipt with business writes. Sends and publishes happen immediately and can survive rollback.

For a source checkout, [add the project reference](../../README.md#installing). The following command requires a feed containing the package.

```sh
dotnet add package Late4dTrain.Route66.Inbox.SqlServer
```

## Register the store

Import `Late4dTrain.Route66.DependencyInjection` and `Microsoft.Extensions.Configuration`. Supply the `Orders` connection string privately.

Register an incoming `PlaceOrder` handler. The [Direct example](../Late4dTrain.Route66.Inbox/README.md#postgresql-example) shows how to register the handler and send the command.

```csharp
var orders = configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Configure the Orders database.");

services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseInbox(inbox =>
    {
        inbox.For<PlaceOrder>();
        inbox.UseSqlServerStore(orders).EnsureCreated();
    });
});
```

For configuration binding, pass `configuration.GetSection("Route66")` to `AddRoute66`, call `inbox.UseSqlServerStore()` and supply `Route66__Inbox__Store__ConnectionString` privately. The provider reads these settings under `Route66:Inbox:Store`. An optional callback overrides the bound values before validation.

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionString` | Required when binding | Connect to an existing SQL Server database |
| `Schema` | `dbo` | Existing schema containing the table |
| `TableName` | `route66_inbox` | Receipt table and prefix for its index |
| `ReservationDomain` | Automatic | Optional stable database label for [nested deliveries](../../README.md#nested-deliveries-and-reservations) through aliases or factories |
| `EnsureCreated` | `false` | Provision on first use or maintenance |

Alternatively, supply a factory to `UseSqlServerStore`. A `Func<DbConnection>` or `Func<IServiceProvider, DbConnection>` must return a fresh `Microsoft.Data.SqlClient.SqlConnection` on every call. Route66 opens it when necessary and disposes it even on failure or cancellation. Use singleton dependencies from the service provider. An explicit connection string or factory uses code-based settings. Choose only one source for connections.

## Enlist a business write

Inject `IInboxSession` from `Late4dTrain.Route66.Inbox` into the handler. Use both session properties inside `HandleAsync` for every participating operation. This example assumes an application-owned `orders` table with an integer key.

```csharp
await using var command = session.Connection.CreateCommand();
command.Transaction = session.Transaction;
command.CommandText = "INSERT INTO orders (id) VALUES (@id)";
var id = command.CreateParameter();
id.ParameterName = "@id";
id.Value = context.Message.Id;
command.Parameters.Add(id);
await command.ExecuteNonQueryAsync(token);
```

Route66 commits after the ordinary handlers succeed. Failure or cancellation before commit rolls back the reservation and enlisted writes. Await every operation and leave transaction control and disposal to Route66. An independent saga transaction or inline Direct call may need a second connection even though broker payload deserialization runs outside the receipt transaction.

## Provisioning and recovery

Use [bounded worker cleanup](../../README.md#receipt-cleanup) to catch up expired Inbox receipts. Watch the oldest expired age alongside blocking, deadlocks and transaction log growth. Reduce `Cleanup.PageSize` if a single delete delays reservations. Retain the existing schema and verify the query plan against your owner and retention distribution before adding an index.

- To provision the inbox before startup, generate the SQL with `SqlServerInboxStore.GetCreateTableScript(options)` in the `Late4dTrain.Route66.Inbox.SqlServer` namespace. Run the script in one transaction to retain the schema lock. Alternatively call `InitializeAsync(token)` on `IInboxStore` with schema permissions. Provision business tables separately.
- Identifiers are quoted and checked before any connection opens. The schema and table joined by a dot must fit 125 UTF-16 code units to leave room in the receipt lock. Derived index names must fit 128 units.
- SQL Server uses transaction-owned application locks for initialization and individual receipts, checks row counts explicitly under `NOCOUNT`, and skips locked rows during cleanup. A receipt suppresses a duplicate only once committed.
- Cleanup deletes only completed receipts for the selected application once they meet the retention threshold. Choose retention longer than your redelivery window.

Give all replicas the same application `Source`, database, schema, table name and [handler and endpoint selections](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers). Keep these settings stable while receipts are in use. Changing a table name directs the store to a different table and leaves receipts in the original table.

See the [inbox guide](../Late4dTrain.Route66.Inbox/README.md) and [provider tests](../Late4dTrain.Route66.Inbox.Tests/README.md).
