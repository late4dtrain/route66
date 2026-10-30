# Route66 sagas

A saga coordinates a process that spans several messages, such as an order that waits for payment before it is confirmed. It keeps state between those messages. Each message it handles is a step: Route66 finds the saga's state by a key taken from the message, runs the step, and saves the state.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.Sagas` | `ISagaHandler<,>`, `ISagaContext<,>`, `ISagaStateStore`, the engine, and `InMemorySagaStateStore` |
| `Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection` | `UseSagas`, `Route66SagaOptions` and `SagaRegistration<,>` |
| `Late4dTrain.Route66.Sagas.SqlServer` | `UseSqlServerStore`: saga state in a SQL Server table ([guide](../Late4dTrain.Route66.Sagas.SqlServer/README.md)) |
| `Late4dTrain.Route66.Sagas.PostgreSql` | `UsePostgreSqlStore`: saga state in a PostgreSQL table ([guide](../Late4dTrain.Route66.Sagas.PostgreSql/README.md)) |
| `Late4dTrain.Route66.Sagas.MongoDb` | `UseMongoDbStore`: saga state in a MongoDB collection ([guide](../Late4dTrain.Route66.Sagas.MongoDb/README.md)) |
| `Late4dTrain.Route66.Sagas.AzureTableStorage` | `UseAzureTableStore`: saga state in an Azure Storage table ([guide](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md)) |

Messages, handlers and routing are described in the [main README](../../README.md).

## Quick start

```csharp
public class CheckoutState
{
    public decimal Total { get; set; }
    public string? Status { get; set; }
}

public class CheckoutSaga :
    ISagaHandler<CheckoutState, OrderPlaced>,
    ISagaHandler<CheckoutState, PaymentReceived>,
    ISagaHandler<CheckoutState, PaymentDeadlinePassed>
{
    public async Task HandleAsync(ISagaContext<CheckoutState, OrderPlaced> context, CancellationToken cancellationToken = default)
    {
        context.State.Total = context.Message.Total;
        context.State.Status = "awaiting payment";
        await context.ScheduleSendAsync(new PaymentDeadlinePassed(context.Message.OrderId), TimeSpan.FromMinutes(30), cancellationToken);
    }

    public async Task HandleAsync(ISagaContext<CheckoutState, PaymentReceived> context, CancellationToken cancellationToken = default)
    {
        await context.PublishAsync(new OrderConfirmed(context.Message.OrderId), cancellationToken);
        context.Finish();
    }

    public async Task HandleAsync(ISagaContext<CheckoutState, PaymentDeadlinePassed> context, CancellationToken cancellationToken = default)
    {
        await context.PublishAsync(new OrderCancelled(context.Message.OrderId), cancellationToken);
        context.Finish();
    }
}
```

```csharp
services.AddRoute66(options =>
{
    // The saga's messages still need routes: in-process here, or received from a broker.
    options.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFor<OrderPlaced>();
        inProcess.RegisterHandlersFor<PaymentReceived>();
        inProcess.RegisterHandlersFor<PaymentDeadlinePassed>();
    });

    options.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<CheckoutSaga, CheckoutState>()
            .Named("late4dtrain.checkout")
            .StartsWith<OrderPlaced>(message => message.OrderId)
            .ContinuesWith<PaymentReceived>(message => message.OrderId)
            .ContinuesWith<PaymentDeadlinePassed>(message => message.OrderId);
    });
});
```

## Steps

A saga is a class implementing `ISagaHandler<TState, TMessage>` once for each message it handles. It doesn't keep anything in fields: Route66 creates it per step, and the state lives on the context. `ISagaContext<TState, TMessage>` is the message context (see [Handlers](../../README.md#handlers)) with:

| Member | What it is |
|---|---|
| `State` | The saga's state, loaded before the step and saved after it. Change it in place. |
| `SagaKey` | The key this saga instance is found by |
| `IsNew` | `true` when this message started the saga |
| `Finish()` | The saga is done: its state is deleted once the step finishes |
| `Message`, `MessageId`, `CorrelationId`, `CausationId` | As on any handler's context |
| `SendAsync`, `PublishAsync`, `ScheduleSendAsync`, `QueryAsync`, … | As on any handler's context; see [Consistency](#consistency) for when they happen |

State is stored as JSON with System.Text.Json's default settings, so it needs a parameterless constructor and public settable properties.

## Registration

`UseSagas` goes inside `AddRoute66`, in any order relative to the transports.

| `Route66SagaOptions` member | What it does |
|---|---|
| `UseInMemoryStore()` | Keeps state in memory: for tests and local development. It is lost when the application stops and isn't shared between instances. |
| `UseSqlServerStore(connectionString, configure?)`, `UsePostgreSqlStore(…)`, `UseMongoDbStore(…)`, `UseAzureTableStore(…)` | Keeps state in a database; see [Stores](#stores). Each comes from its own package. |
| `UseStore<TStore>()`, `UseStore(serviceProvider => store)` | Uses your own `ISagaStateStore`. The application has one saga store; the last one chosen wins. |
| `Add<TSaga, TState>()` | Registers a saga and returns its `SagaRegistration` |

| `SagaRegistration<TSaga, TState>` member | What it does |
|---|---|
| `StartsWith<TMessage>(message => key)` | `TMessage` begins the saga when none is running for its key, and continues it when one is |
| `ContinuesWith<TMessage>(message => key)` | `TMessage` continues a running saga. If none is running for its key, the message is logged and ignored. |
| `Named(string)` | The saga's name in the store. Set it so that renaming the class doesn't orphan stored sagas. Defaults to the class's full name. |

- **Keys:** a key can be any value. A `Guid`, number or date is stored in the invariant culture, and anything else by its `ToString()`. Each message type maps to a saga once.
- **Requirements:** a saga needs at least one `StartsWith`, and its class must implement `ISagaHandler` for every message it maps.
- **Messages and handlers:** a saga can handle commands and events, but not queries. It handles them as their ordinary handler, so a command a saga maps can't also have an `ICommandHandler`. An event can still have other handlers, including other sagas.
- **Routes:** the saga runs for its messages however they arrive, in-process or received from a broker. They still need routes.

## How a step runs

1. The message's key is taken by its mapping, and the saga is looked up by its name and that key.
2. **No saga is running:** a `StartsWith` message begins one with a new `TState`. A `ContinuesWith` message is logged and ignored.
3. The step runs.
4. **Saving:** the state is inserted for a new saga or updated for an existing one. When the step called `Finish()`, it is deleted instead. A saga that starts and finishes in the same step is never stored.
5. The commands and events the step sent or published go out.

## Consistency

**Concurrent messages.** Two messages for the same saga can be handled at once, by parallel consumers or several instances. Every save is conditional on the version the step loaded. If another message saved first, the save fails with `SagaConflictException`, and the step runs again on the newer state, up to five times in all. The same happens when two starting messages race: the second runs again as a continuation of the saga the first one created. After five attempts the exception reaches the transport, which delivers the message again.

**Held sends.** Commands and events a step sends or publishes are held until the state has been saved. If the save loses a race, they are dropped, because the step runs again and sends them again. So a step's messages go out once, and only for state that was saved.

**What isn't held.** Scheduling, cancelling a scheduled message, and queries happen straight away. A step that runs again because of a conflict schedules its message again, so a reminder may arrive twice. Steps that handle reminders should check the state, as with any [scheduled message](../../README.md#cancelling-a-scheduled-message):

```csharp
public async Task HandleAsync(ISagaContext<CheckoutState, PaymentDeadlinePassed> context, CancellationToken cancellationToken = default)
{
    if (context.State.Status != "awaiting payment")
    {
        return;   // already paid or cancelled
    }
    // …
}
```

**Not covered yet.** The held messages are sent after the state is saved. If sending fails at that point, the state has moved on but the messages are lost. A transactional outbox, which stores outgoing messages with the state, will close that gap. Brokers can also deliver a message more than once, and a step that already succeeded then runs again. Make steps safe to repeat until duplicate detection is added.

## Stores

Pick the store that matches the database the application already uses. It holds every saga, whichever transport delivers its messages.

| Store | Where | Version checked on every change | Create first |
|---|---|---|---|
| `UseInMemoryStore()` | Memory | A counter | Nothing |
| `UseSqlServerStore(connectionString)` | Table `[dbo].[Route66Sagas]` | A `BIGINT` counter | The table: `SqlServerSagaStateStore.GetCreateTableScript(options)` |
| `UsePostgreSqlStore(connectionString)` | Table `"public"."route66_sagas"`, state as `jsonb` | A `bigint` counter | The table: `PostgreSqlSagaStateStore.GetCreateTableScript(options)` |
| `UseMongoDbStore(connectionString)` | Collection `route66_sagas` in database `route66` | A `version` field | Nothing: the saga's name and key are the document's `_id`, so MongoDB keeps them unique without an index |
| `UseAzureTableStore(connectionString)` | Table `Route66Sagas`: saga name as partition key, saga key as row key | The entity's ETag | The table: `AzureTableSagaStateStore.CreateTableIfNotExistsAsync()` |

Each `Use…Store` takes an optional `configure` callback to change the defaults:

```csharp
sagas.UseSqlServerStore(connectionString, sqlServer =>
{
    sqlServer.Schema = "messaging";
    sqlServer.TableName = "Sagas";
});
```

| Options | Members |
|---|---|
| `SqlServerSagaStoreOptions` | `ConnectionString`, `Schema` (`dbo`), `TableName` (`Route66Sagas`) |
| `PostgreSqlSagaStoreOptions` | `ConnectionString`, `Schema` (`public`), `TableName` (`route66_sagas`) |
| `MongoDbSagaStoreOptions` | `ConnectionString`, `DatabaseName` (`route66`), `CollectionName` (`route66_sagas`) |
| `AzureTableSagaStoreOptions` | `ConnectionString`, `TableName` (`Route66Sagas`) |

The SQL scripts are idempotent (`IF OBJECT_ID … IS NULL` and `CREATE TABLE IF NOT EXISTS`), so they can run in your migrations. For example, the SQL Server table:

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

### Limits

Each store's guide covers its limits in detail. In short:

| Store | Saga name | Saga key | State | Other |
|---|---|---|---|---|
| [In-memory](#registration) | Any | Any | Any | Lost when the application stops; not shared between instances |
| [SQL Server](../Late4dTrain.Route66.Sagas.SqlServer/README.md#limits) | 200 characters | 250 characters | 2 GB (`NVARCHAR(MAX)`) | Name and key limits keep the primary key within SQL Server's 900-byte limit |
| [PostgreSQL](../Late4dTrain.Route66.Sagas.PostgreSql/README.md#limits) | 200 characters | 250 characters | About 255 MB (`jsonb`) | `jsonb` reformats the JSON text; the values are unchanged |
| [MongoDB](../Late4dTrain.Route66.Sagas.MongoDb/README.md#limits) | Any | Any | 16 MB per document | State is stored as JSON text, so it can't be queried field by field |
| [Azure Table Storage](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits) | About 1 KiB, escaped | About 1 KiB, escaped | 32,768 characters | Larger states throw `InvalidOperationException` before anything is sent; names and keys are URI-escaped |

A saga's state should stay small anyway: it is read and written on every step. Keep references to large data, not the data itself.

The stores open a connection per operation and rely on each driver's connection pooling. SQL Server uses `Microsoft.Data.SqlClient` 5.2, PostgreSQL `Npgsql` 8.0, MongoDB `MongoDB.Driver` 3.13 and Azure Table Storage `Azure.Data.Tables` 12.13. These are the newest lines that still support .NET Standard 2.1.

### Writing a store

`ISagaStateStore` keeps each saga's state as JSON, under its name and key, with an opaque version token:

| Method | Must |
|---|---|
| `FindAsync(name, key)` | Return the state and its version, or `null` |
| `InsertAsync(name, key, state)` | Throw `SagaConflictException` if the saga already exists |
| `UpdateAsync(name, key, state, version)` | Throw `SagaConflictException` unless the stored version is still `version`, then store a new version |
| `DeleteAsync(name, key, version)` | Throw `SagaConflictException` unless the stored version is still `version` |

The version is whatever suits the store, such as a counter or an Azure Table ETag. A store may reformat the JSON, as long as the values read back the same. Deleting a saga that is already gone is a conflict too, because another message finished it first.

`Late4dTrain.Route66.Sagas.Tests` has a contract test suite, `SagaStateStoreContractTests<TFixture>`, that every store passes. A store's fixture only says how to create it. The durable stores run it against real databases when these are set, and skip it otherwise:

| Variable | Example |
|---|---|
| `ROUTE66_SQLSERVER_CONNECTION_STRING` | `Server=localhost,1433;Database=route66_tests;User ID=sa;Password=…;TrustServerCertificate=true` |
| `ROUTE66_POSTGRESQL_CONNECTION_STRING` | `Host=localhost;Username=route66;Password=…;Database=route66` |
| `ROUTE66_MONGODB_CONNECTION_STRING` | `mongodb://localhost:27017` |
| `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | Azurite's development storage connection string, with its `TableEndpoint` |

## Errors

| Situation | Thrown | Message |
|---|---|---|
| No store chosen in `UseSagas` | During `AddRoute66` | `Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.` |
| A saga maps a message but doesn't implement its `ISagaHandler` | During `AddRoute66` | `<Saga> maps <Message> but doesn't implement ISagaHandler<<State>, <Message>>.` |
| A saga has no `StartsWith` | During `AddRoute66` | `<Saga> has no message it StartsWith, so it could never begin.` |
| A message type mapped twice in one saga | During `AddRoute66` | `<Saga> already maps <Message>. …` |
| A saga maps a query | During `AddRoute66` | `A saga can only handle commands and events; <Message> is neither.` |
| A command handled by both a saga and an `ICommandHandler` | During `AddRoute66` | `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` |
| Five saves in a row lost a race | When handling | `SagaConflictException` |
| An Azure Table store's state is over 32,768 characters | When saving | `InvalidOperationException` |

All but the last are `InvalidOperationException`.
