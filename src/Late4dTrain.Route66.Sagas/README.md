# Route66 sagas

A saga coordinates a process that spans several messages, such as an order that waits for payment before it is confirmed. It keeps state between those messages. Each message it handles is a step: Route66 finds the saga's state by a key taken from the message, runs the step, and saves the state.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.Sagas` | `ISagaHandler<,>` and the start, continue, end and cancel handler interfaces; `ISagaContext<,>`, `ISagaStateStore`, the engine, and `InMemorySagaStateStore` |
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
    IStartSagaHandler<CheckoutState, OrderPlaced>,
    IEndSagaHandler<CheckoutState, PaymentReceived>,
    ICancelSagaHandler<CheckoutState, PaymentDeadlinePassed>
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
    }

    public async Task HandleAsync(ISagaContext<CheckoutState, PaymentDeadlinePassed> context, CancellationToken cancellationToken = default)
    {
        await context.PublishAsync(new OrderCancelled(context.Message.OrderId), cancellationToken);
    }
}
```

```csharp
services.AddRoute66(options =>
{
    // Receive messages through Direct; declare the saga's outgoing routes explicitly.
    options.UseDirect(direct =>
    {
        direct.Receive<OrderPlaced>();
        direct.Receive<PaymentReceived>();
        direct.ScheduleSend<PaymentDeadlinePassed>();
        direct.Publish<OrderConfirmed>();
        direct.Publish<OrderCancelled>();
    });

    options.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<CheckoutSaga, CheckoutState>()
            .Named("late4dtrain.checkout")
            .StartsWith<OrderPlaced>(message => message.OrderId)
            .EndsWith<PaymentReceived>(message => message.OrderId)
            .CancelsWith<PaymentDeadlinePassed>(message => message.OrderId);
    });
});
```

The saga class declares each message's role through its handler interface, and the matching `StartsWith`, `ContinuesWith`, `EndsWith` or `CancelsWith` mapping registers its adapter as transient. End and cancel handlers automatically apply their outcome after returning successfully. Direct `Receive` calls select local routes for incoming saga messages. `ScheduleSend` marks the deadline command's route for scheduled use, and `Publish` declares the saga's outgoing event routes. These declarations do not need `WithHandler` or separate `AddTransient` calls for the saga adapters. For a broker, use `Receive<T>().From(queue)` or the Service Bus topic subscription form instead.

## Steps

A saga implements the lifecycle interface that matches each mapped message: `IStartSagaHandler`, `IContinueSagaHandler`, `IEndSagaHandler` or `ICancelSagaHandler`. Each inherits `ISagaHandler<TState, TMessage>`, which supplies `HandleAsync`. The class doesn't keep anything in fields: Route66 creates it per step, and the state lives on the context. `ISagaContext<TState, TMessage>` is the message context (see [Handlers](../../README.md#handlers)) with:

| Member | What it is |
|---|---|
| `State` | The saga's state, loaded before the step and saved after it. Change it in place. |
| `SagaKey` | The key this saga instance is found by |
| `IsNew` | `true` when this message started the saga |
| `Finish()` | Conditionally completes a start or continue step; state is removed after buffered messages are sent |
| `Cancel()` | Conditionally cancels a start or continue step; this does not undo earlier work |
| `IsFinished`, `IsCancelled` | Whether this step requested a terminal outcome; end and cancel roles apply theirs after the handler returns |
| `Message`, `MessageId`, `CorrelationId`, `CausationId` | As on any handler's context |
| `SendAsync`, `PublishAsync`, `ScheduleSendAsync`, `QueryAsync`, … | As on any handler's context; see [Consistency](#consistency) for when they happen |

A saga is created per step, as a transient, so it has nowhere to keep anything between steps: that's what `State` is for. (Registering `TSaga` yourself with another lifetime wins, which defeats this — don't.)

### State

State is stored as JSON, serialized with System.Text.Json's **default** settings. That isn't the serializer you may have chosen for messages, and it can't be configured. `TState` needs a parameterless constructor — the type constraint requires one — and public settable properties.

What that means as a saga's state changes over releases:

| Change | What happens to a saga already running |
|---|---|
| A property added | It takes its `new TState()` value, not `null`, when the old JSON is read |
| A property removed | Its stored value is dropped at the next save |
| A property renamed | The old value is lost, silently; the new property takes its default |
| A property's type changed | Reading throws, and the step fails |
| An enum's numbers changed | Enums are stored as numbers, so the meaning of stored values changes |

Matching is case-sensitive, and the state is serialized as the declared `TState`, so a derived state's extra properties are never written. For a long-running saga, treat its state like any other stored schema: add properties, don't rename or repurpose them, and give the saga an explicit `Named(…)` so the class can be moved.

## Registration

`UseSagas` goes inside `AddRoute66`, in any order relative to the transports.

| `Route66SagaOptions` member | What it does |
|---|---|
| `UseInMemoryStore()` | Keeps state in memory: for tests and local development. It is lost when the application stops and isn't shared between instances. |
| `….EnsureCreated()` | On the `SagaStoreBuilder` every store method returns: creates the store's tables or collections at startup. See [Creating the schema](#creating-the-schema). |
| `UseSqlServerStore(connectionString, configure?)`, `UsePostgreSqlStore(…)`, `UseMongoDbStore(…)`, `UseAzureTableStore(…)` | Keeps state in a database; see [Stores](#stores). Each comes from its own package. |
| `UseStore<TStore>()`, `UseStore(serviceProvider => store)` | Uses your own `ISagaStateStore`. The application has one saga store; the last one chosen wins. |
| `UnsentMessageResendInterval` | How often the resender looks for messages sagas stored but couldn't send, and how long such messages wait before it sends them. Default: 30 seconds. See [Consistency](#consistency). |
| `HandledMessageIdsToKeep` | How many of the messages a saga handled most recently it remembers by ID, to skip one delivered again. Default: 100. See [Consistency](#consistency). |
| `Add<TSaga, TState>()` | Registers a saga and returns its `SagaRegistration` |

| `SagaRegistration<TSaga, TState>` member | What it does |
|---|---|
| `StartsWith<TMessage>(message => key)` | `TMessage` begins the saga when none is running for its key, and continues it when one is |
| `ContinuesWith<TMessage>(message => key)` | `TMessage` continues a running saga. If none is running for its key, the message is logged and ignored. |
| `EndsWith<TMessage>(message => key)` | Runs for a running saga, then completes it after the handler returns successfully |
| `CancelsWith<TMessage>(message => key)` | Runs for a running saga, then cancels it after the handler returns successfully |
| `Named(string)` | The saga's name in the store. Set it so that renaming the class doesn't orphan stored sagas. Defaults to the class's full name. |

- **Keys:** a key can be any value. A `Guid`, number or date is stored in the invariant culture, and anything else by its `ToString()`. Each message type maps to a saga once. A mapping that returns `null` throws when the message arrives, so map to something every message of that type has.
- **Requirements:** a saga needs at least one `StartsWith`, and its class must implement exactly the lifecycle interface matching every mapping. It can have more than one `StartsWith`, for a process that any of several messages may begin, whichever arrives first.
- **Conditional outcomes:** start and continue handlers can call `Finish()` or `Cancel()` after checking the message and state. An end or cancel role applies its outcome automatically after the handler succeeds.
- **Once each:** register a saga with `Add<TSaga, TState>()` once. Adding the same saga twice registers its handlers twice, which then fails as "multiple handlers" for any command it maps.
- **Messages and handlers:** a saga can handle commands and events, but not queries. It handles them as their ordinary handler, so a command a saga maps can't also have an `ICommandHandler`. An event can still have other handlers, including other sagas.
- **Routes:** the saga runs for its messages however they arrive, through Direct or received from a broker. They still need routes.

## How a step runs

1. **Finding the saga:** the message's key is taken by its mapping, and the saga is looked up by its name and that key. If an earlier step's messages are still stored unsent, they go out first, so the saga's messages keep their order.
2. **Already handled:** if the saga remembers the message's ID, the message was delivered again, and it is logged and skipped.
3. **No saga is running:** a `StartsWith` message begins one with a new `TState`. A `ContinuesWith` message is logged and ignored.
4. The step runs.
5. **Saving:** the state is saved together with the commands and events the step sent or published, and the message's ID, in one write. A new saga is inserted, an existing one updated. `EndsWith`, `CancelsWith`, `Finish()` or `Cancel()` clears the state; unsent messages remain until delivered, then the record is deleted. A saga that starts and terminates in one step without sending anything is never stored.
6. **Sending:** the stored messages go out, then they are cleared from the saga, and a terminal saga is deleted.

## Consistency

**Concurrent messages.** Two messages for the same saga can be handled at once, by parallel consumers or several instances. Every save is conditional on the version the step loaded. If another message saved first, the save fails with `SagaConflictException`, and the step runs again on the newer state. The same happens when two starting messages race: the second runs again as a continuation of the saga the first one created.

A step gets five attempts in all, and sending a previous step's leftover messages uses one of them, so a step that finds leftovers has four attempts left for conflicts. After the last one the `SagaConflictException` leaves the handler. What happens then depends on how the message arrived: a broker delivers it again, and with Direct delivery it reaches whoever called `SendAsync` or `PublishAsync`, because the saga is an ordinary handler there and nothing redelivers it.

**Messages are stored with the state (a transactional outbox).** Commands and events a step sends or publishes aren't sent at once. They are stored in the same write as the saga's state, so the state can't move on without its messages, and no message goes out for a state that wasn't saved. If the save loses a race, they are dropped, because the step runs again. Each one gets its message ID, correlation ID and causation ID when the step sends it, and keeps them however many times it is sent.

**Sending after the save.** Once saved, the messages are sent and then cleared from the saga. If sending fails, the step still counts as done, and the message that triggered it isn't delivered again. The messages stay stored and go out either with the saga's next step, before it runs, or through the resender.

**Direct calls back into the same saga.** A Direct command or event can reach the same saga key while its saved batch is going out. That step runs inline and saves its changes with any new messages appended to the batch. Route66 finishes the original batch before sending the new messages. A failed send leaves the outstanding batch available for retry with the original message IDs.

**The resender.** A hosted service started by `UseSagas` looks for sagas whose messages have been unsent for longer than `UnsentMessageResendInterval`, and sends them. That covers a failed send and an application that stopped between saving and sending. Run the application on the .NET Generic Host or ASP.NET Core for it to run.

- **Timing.** The resender waits one interval before its first sweep and again after each sweep finishes. Each sweep processes up to 100 sagas.
- **Retries.** When a sweep is full, the resender keeps the same cutoff for the next sweep. If a send fails, it conditionally writes the unchanged record back to refresh its modification time. That lets other eligible sagas go first, even when the store scans in key order. The failed messages keep their original IDs and become eligible again on a later pass. A concurrent change wins the version check. Custom stores should update the modification time on every successful write, even when the contents are unchanged.
- **Clocks.** The resender calculates the cutoff using the application's clock. SQL Server, PostgreSQL and Azure Tables timestamp records on the server. MongoDB and the in-memory store use the writing application's clock. Clock differences can affect when a record becomes eligible.

**At least once.** A message can go out more than once, for example when the resender and the saga's next step send the same leftover messages at the same time. It always goes out under the same message ID, so a receiver can recognise the repeat. (Clearing the messages after they're sent is itself conditional, and a lost race there is ignored rather than retried — which is exactly the case that sends them twice.)

**Don't rename or move a message class while any are stored unsent.** A stored message keeps its .NET type name and assembly, and is resolved by that name when it's sent. If the type can no longer be found, the saga can never get past sending its leftovers: every later step fails first, and the resender logs a failure each sweep, forever. Before renaming or moving a message type, or retiring its assembly, let the stored messages drain — and remember that a saga waiting on a reminder may hold them for as long as that reminder.

**If a step throws** — anything other than a conflict — nothing is saved: not the state, not the messages it sent, not the message's ID. The exception leaves the handler, so a broker delivers the message again and the whole step runs again from the state it had before.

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

**Duplicates are skipped.** Each saga remembers the last `HandledMessageIdsToKeep` deliveries in the same write as its state. Direct deliveries use the message ID. Broker deliveries use the CloudEvents `source` and `id` together, so different producers can use the same ID. Handlers and logs still see the original ID.

When upgrading from ID-only detection, existing sagas have no producer information for earlier broker deliveries. A redelivery of one of those messages can run again after the upgrade. No store schema change is needed.

What duplicate detection doesn't cover:
- **Ordinary handlers** have separate, optional [duplicate detection for broker deliveries](../../README.md#messages-delivered-more-than-once). Make their effects idempotent even when that option is enabled.
- **After a saga ends or is cancelled:** its record is deleted, IDs included. A duplicate of its starting message that arrives later starts it again. Where that matters, keep a completed marker in application state instead of ending or cancelling the saga.
- **An older message:** one delivered again after the saga has handled `HandledMessageIdsToKeep` newer ones runs again.
- **Different IDs:** two separate sends of an equal message are two messages, and both run.

## Stores

Pick the store that matches the database the application already uses. It holds every saga, whichever transport delivers its messages.

| Store | Where | Version checked on every change | What `EnsureCreated()` creates |
|---|---|---|---|
| `UseInMemoryStore()` | Memory | A counter | Nothing; there is nothing to create |
| `UseSqlServerStore(connectionString)` | Table `[dbo].[Route66Sagas]` | A `BIGINT` counter | The schema if it isn't `dbo` and is missing, the table, and its filtered index |
| `UsePostgreSqlStore(connectionString)` | Table `"public"."route66_sagas"`, state as `jsonb` | A `bigint` counter | The schema if missing, the table, and its partial index |
| `UseMongoDbStore(connectionString)` | Collection `route66_sagas` in database `route66` | A `version` field | The collection, and a partial index on `updatedAt` for the resender. The saga's name and key are the document's `_id`, so MongoDB keeps them unique without an index. |
| `UseAzureTableStore(connectionString)` | Table `Route66Sagas`: saga name as partition key, saga key as row key | The entity's ETag | The table |

### Creating the schema

Each `Use…Store` returns a `SagaStoreBuilder`. Call `EnsureCreated()` on it to have the store create what it needs when the application starts:

```csharp
sagas.UseSqlServerStore(connectionString).EnsureCreated();
```

- **Startup order:** it runs in a hosted service registered first among the hosted services, so the tables exist before anything starts receiving.
- **Safe to repeat:** it only creates what is missing and leaves existing tables, indexes and data alone, so it can run on every start.
- **Permissions:** the application's credentials need permission to create schemas, tables and indexes. Where they shouldn't have that, as is common in production, leave `EnsureCreated()` out and create the schema in your migrations. `SqlServerSagaStateStore.GetCreateTableScript(options)` and `PostgreSqlSagaStateStore.GetCreateTableScript(options)` return the same idempotent scripts it runs.
- **Without the Generic Host,** for example in a console application or a test, call `await serviceProvider.EnsureSagaStoreCreatedAsync()` instead.
- **Your own store:** it can take part by implementing `ISagaStoreSchema`. Calling `EnsureCreated()` for a store that doesn't implement it fails at startup.

### Options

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

The SQL Server table, as `GetCreateTableScript` and `EnsureCreated()` create it:

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaName] NVARCHAR(200) NOT NULL,
    [SagaKey] NVARCHAR(250) NOT NULL,
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaName], [SagaKey])
);
CREATE INDEX [IX_Route66Sagas_Unsent] ON [dbo].[Route66Sagas] ([UpdatedAt]) WHERE [UnsentMessages] IS NOT NULL;
```

### Limits

Each store's guide covers its limits in detail. In short:

| Store | Saga name | Saga key | State | Other |
|---|---|---|---|---|
| [In-memory](#registration) | Any | Any | Any | Lost when the application stops; not shared between instances |
| [SQL Server](../Late4dTrain.Route66.Sagas.SqlServer/README.md#limits) | 200 characters | 250 characters | 2 GB (`NVARCHAR(MAX)`) | Name and key limits keep the primary key within SQL Server's 900-byte limit; longer ones throw `InvalidOperationException` |
| [PostgreSQL](../Late4dTrain.Route66.Sagas.PostgreSql/README.md#limits) | 200 characters | 250 characters | About 255 MB (`jsonb`) | `jsonb` reformats the JSON text; the values are unchanged |
| [MongoDB](../Late4dTrain.Route66.Sagas.MongoDb/README.md#limits) | Any | Any | 16 MB per document | State is stored as JSON text, so it can't be queried field by field |
| [Azure Table Storage](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits) | About 1 KiB, escaped | About 1 KiB, escaped | 32,768 characters, and the same again for a step's unsent messages and for the handled message IDs | Larger states throw `InvalidOperationException` before anything is sent; names and keys are URI-escaped |

A saga's state should stay small anyway: it is read and written on every step. Keep references to large data, not the data itself.

The stores open a connection per operation and rely on each driver's connection pooling. SQL Server uses `Microsoft.Data.SqlClient` 5.2, PostgreSQL `Npgsql` 8.0, MongoDB `MongoDB.Driver` 3.13 and Azure Table Storage `Azure.Data.Tables` 12.13. These are the newest lines that still support .NET Standard 2.1.

### Writing a store

`ISagaStateStore` keeps each saga's `SagaRecord` under its name and key, with an opaque version token. The record holds the state, the unsent messages and the handled message IDs, all JSON, any of them `null`; the store writes them together:

| Method | Must |
|---|---|
| `FindAsync(name, key)` | Return the record and its version, or `null` |
| `InsertAsync(name, key, record)` | Throw `SagaConflictException` if the saga already exists; return the new version |
| `UpdateAsync(name, key, record, version)` | Throw `SagaConflictException` unless the stored version is still `version`; store the record and return a new version |
| `DeleteAsync(name, key, version)` | Throw `SagaConflictException` unless the stored version is still `version` |
| `FindWithUnsentMessagesAsync(changedBefore, maxCount)` | Return up to `maxCount` sagas that have unsent messages and were last changed before `changedBefore`, for the resender |

Treat versions as opaque. After deleting a saga and creating another with the same name and key, an update or delete using the old version must fail. The in-memory store uses one counter across all keys. SQL Server, PostgreSQL and MongoDB start each new counter at a random 62-bit offset, so existing records and schemas need no migration. Azure Table Storage uses its own ETag.

A store may reformat the JSON, as long as the values read back the same. Deleting a saga that is already gone is a conflict too, because another message finished it first.

`Late4dTrain.Route66.Sagas.Tests` has a contract test suite, `SagaStateStoreContractTests<TFixture>`, that every store passes. A store's fixture only says how to create it. The durable stores run it against real databases when these are set, and skip it otherwise:

| Variable | Example |
|---|---|
| `ROUTE66_SQLSERVER_CONNECTION_STRING` | `Server=localhost,1433;Database=route66_tests;User ID=sa;Password=…;TrustServerCertificate=true` |
| `ROUTE66_POSTGRESQL_CONNECTION_STRING` | `Host=localhost;Username=route66;Password=…;Database=route66` |
| `ROUTE66_MONGODB_CONNECTION_STRING` | `mongodb://localhost:27017` |
| `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | Azurite's development storage connection string, with its `TableEndpoint` |

## Configuration

When `AddRoute66` was given configuration, `UseSagas` reads its `Sagas` section. A store's `Use…Store()`, without a connection string, reads its subsection of it. Saga definitions stay in code. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

```json
"Sagas": {
  "UnsentMessageResendInterval": "00:00:30",
  "HandledMessageIdsToKeep": 100,
  "SqlServer": { "ConnectionString": "Server=…", "Schema": "messaging", "TableName": "Sagas", "EnsureCreated": true }
}
```

| Setting | Same as |
|---|---|
| `UnsentMessageResendInterval` | `UnsentMessageResendInterval`, a `TimeSpan` |
| `HandledMessageIdsToKeep` | `HandledMessageIdsToKeep` |
| `SqlServer` | `UseSqlServerStore()`: `ConnectionString` (required), `Schema`, `TableName`, `EnsureCreated` |
| `PostgreSql` | `UsePostgreSqlStore()`: `ConnectionString` (required), `Schema`, `TableName`, `EnsureCreated` |
| `MongoDb` | `UseMongoDbStore()`: `ConnectionString` (required), `DatabaseName`, `CollectionName`, `EnsureCreated` |
| `AzureTables` | `UseAzureTableStore()`: `ConnectionString` (required), `TableName`, `EnsureCreated` |

Each callback runs after its section is read, so code can change any of these. Only the section of the store you call is read; the others are ignored.

## Logging

Saga steps log under the category `Late4dTrain.Route66.Sagas.SagaRunner`. Each entry carries `SagaName` and `SagaKey`.

| Level | What's logged |
|---|---|
| Debug | A saga starting and finishing, and a step running again because another message changed the saga first |
| Information | A message skipped as already handled, or ignored because its saga isn't running; the resender sending a saga's leftover messages |
| Warning | A step's messages that couldn't be sent after it was saved (they're kept with the saga), and a failed resend |
| Error | The resender failing to search the store |

**Saga keys are logged, so don't use personal data, such as an email address, as a key.** Saga state and message contents are never logged. See [Logging](../../README.md#logging) for the event IDs (5000–5999).

**Metrics:**
- **Conflicts:** `route66.saga.conflicts` counts steps run again because another message changed the saga first.
- **Skipped messages:** `route66.saga.skipped_messages` counts messages skipped as already handled, or because no saga was running for them.
- **Attributes:** both carry the saga's name as `route66.saga.name`. `route66.saga.skipped_messages` also carries `route66.saga.skip_reason`, either `already_handled` or `not_running`. The saga's key isn't an attribute: keys would make too many distinct values.
- **Spans:** a saga step runs inside its message's `handle` span. See [Tracing and metrics](../../README.md#tracing-and-metrics).

## Errors

| Situation | Thrown | Message |
|---|---|---|
| No store chosen in `UseSagas` | During `AddRoute66` | `Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.` |
| A saga maps a message but doesn't implement the matching lifecycle handler interface | During `AddRoute66` | The error names the saga, role and required interface. |
| A saga has no `StartsWith` | During `AddRoute66` | `<Saga> has no message it StartsWith, so it could never begin.` |
| A message type mapped twice in one saga | During `AddRoute66` | `<Saga> already maps <Message>. …` |
| A saga maps a query | During `AddRoute66` | `A saga can only handle commands and events; <Message> is neither.` |
| A command handled by both a saga and an `ICommandHandler` | During `AddRoute66` | `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` |
| Five saves in a row lost a race | When handling | `SagaConflictException` |
| `EnsureCreated()` or `EnsureSagaStoreCreatedAsync()` for a store that doesn't implement `ISagaStoreSchema` | At startup | `InvalidOperationException`: `The saga store <Type> can't create its own schema: …` |
| A message gives no saga key | When handling | `InvalidOperationException`: `A message for <Saga> gave no saga key.` |
| An Azure Table store's state, unsent messages or handled IDs over 32,768 characters | When saving | `InvalidOperationException` |
| A SQL Server store's saga name over 200 characters, or key over 250 | When loading or saving | `InvalidOperationException` |
| `HandledMessageIdsToKeep` below 1 | During `AddRoute66` | `ArgumentOutOfRangeException` |
| `Named("")`, or whitespace | During `AddRoute66` | `ArgumentException` |

All but the last three are `InvalidOperationException`; `SagaConflictException` carries the saga's `SagaName` and `SagaKey`.
