# Route66

Route66 is a message routing library for .NET that decouples message senders from their handlers via a transport abstraction. Each message type is routed to one transport: handled in the same process, or sent through Azure Service Bus or RabbitMQ as a CloudEvent. This document covers the shared concepts and the in-process setup.

Each transport has its own guide, listing all of its options:

- [InProcess](src/Late4dTrain.Route66.InProcess/README.md): commands, queries and events handled in the same process
- [Azure Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md): commands and queries to queues, events to topics
- [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md): commands and queries to queues, events to exchanges

[Sagas](src/Late4dTrain.Route66.Sagas/README.md) coordinate processes that span several messages, on any transport.

**Demos:** [demo/](demo/README.md) has a runnable demo for each transport (in-process, Azure Service Bus and RabbitMQ), and one that uses all three at once, covering commands, queries, events, scheduling and sagas.

## Packages

| Package | Description |
|---|---|
| `Late4dTrain.Route66.Core` | Core abstractions (message, handler, router and transport interfaces) and the `Route66Router` that every transport adds routes to |
| `Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection` | `AddRoute66` and the `Route66Builder` that each transport's `Use…` method extends |
| `Late4dTrain.Route66.InProcess` | InProcess transport implementation ([guide](src/Late4dTrain.Route66.InProcess/README.md)) |
| `Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection` | `UseInProcess` for wiring up InProcess routes |
| `Late4dTrain.Route66.Serialization.SystemTextJson` | `SystemTextJsonMessageSerializer`, the default serializer for broker transports |
| `Late4dTrain.Route66.AzureServiceBus` | Azure Service Bus transport implementation ([guide](src/Late4dTrain.Route66.AzureServiceBus/README.md)) |
| `Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `UseAzureServiceBus` for wiring up Azure Service Bus routes |
| `Late4dTrain.Route66.RabbitMq` | RabbitMQ transport implementation ([guide](src/Late4dTrain.Route66.RabbitMq/README.md)) |
| `Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` | `UseRabbitMq` for wiring up RabbitMQ routes |
| `Late4dTrain.Route66.Sagas` | Sagas: steps, the engine, the state store contract and an in-memory store ([guide](src/Late4dTrain.Route66.Sagas/README.md)) |
| `Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection` | `UseSagas` for registering sagas and their store |
| `Late4dTrain.Route66.Sagas.SqlServer`, `.PostgreSql`, `.MongoDb`, `.AzureTableStorage` | Durable saga stores: `UseSqlServerStore`, `UsePostgreSqlStore`, `UseMongoDbStore`, `UseAzureTableStore`; each has a guide with its limits ([SQL Server](src/Late4dTrain.Route66.Sagas.SqlServer/README.md), [PostgreSQL](src/Late4dTrain.Route66.Sagas.PostgreSql/README.md), [MongoDB](src/Late4dTrain.Route66.Sagas.MongoDb/README.md), [Azure Tables](src/Late4dTrain.Route66.Sagas.AzureTableStorage/README.md)) |

---

## Message types

All messages implement `IMessage`, an empty marker interface: a message carries only its own data. Its ID, correlation ID and causation ID travel alongside it. In-process they are on the handler's context; on a broker they are CloudEvents attributes. See [Correlation and causation](#correlation-and-causation).

| Interface | Purpose |
|---|---|
| `ICommand` | A fire-and-forget instruction that mutates state |
| `IEvent` | A notification that something has happened (fan-out to zero or more handlers) |
| `IQuery<TResult>` | A read request that returns a typed result |

```csharp
public sealed record CreateDinner(Guid DinnerId) : ICommand;

[MessageType("com.late4dtrain.dinner.created.v1")]
public sealed record DinnerCreated(Guid DinnerId) : IEvent;

public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerDetails>;
```

---

## Handlers

| Interface | Receives | Constraint |
|---|---|---|
| `ICommandHandler<TCommand>` | `IMessageContext<TCommand>` | Exactly **one** per command type |
| `IQueryHandler<TQuery, TResult>` | `IQueryContext<TQuery>` | Exactly **one** per query type |
| `IEventHandler<TEvent>` | `IMessageContext<TEvent>` | Zero or more per event type |

A handler receives a context rather than just the message:

- `context.Message` is the message (`context.Query` for a query).
- `context.MessageId`, `context.CorrelationId` and `context.CausationId` say where the message sits in its conversation; see [Correlation and causation](#correlation-and-causation).
- `IMessageContext` is also an `IRoute66Router`. A command or event handler can send, publish, query, schedule and cancel through it without injecting a router. Each message still goes to the transport its type is routed to, so in-process, Azure Service Bus and RabbitMQ routes can be mixed freely.
- `IQueryContext` can only run other queries, because answering a query shouldn't change anything.

Commands don't return a result, which keeps their handlers the same whether a command is handled in-process or sent over a broker.

```csharp
public class CreateDinnerHandler : ICommandHandler<CreateDinner>
{
    public async Task HandleAsync(IMessageContext<CreateDinner> context, CancellationToken cancellationToken = default)
    {
        // create the dinner…
        await context.PublishAsync(new DinnerCreated(context.Message.DinnerId), cancellationToken);
    }
}

public class GetDinnerHandler : IQueryHandler<GetDinner, DinnerDetails>
{
    public Task<DinnerDetails> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DinnerDetails(context.Query.DinnerId, "in-process"));
    }
}

public class DinnerCreatedAuditHandler : IEventHandler<DinnerCreated>
{
    public Task HandleAsync(IMessageContext<DinnerCreated> context, CancellationToken cancellationToken = default)
    {
        // audit log, keyed by context.CorrelationId
        return Task.CompletedTask;
    }
}
```

---

## Registration

### 1. Add handlers to the DI container

Register command and query handlers before calling `AddRoute66`, which checks that each has exactly one once its configuration has finished, so the order of the `Use…` calls inside it doesn't matter. Event handlers are resolved when the event is published, so they can be registered at any point.

Every dispatch resolves its handlers from a new DI scope, so scoped dependencies such as a `DbContext` work as expected.

```csharp
// Commands — exactly one handler required
services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

// Queries — exactly one handler required
services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

// Events — zero or more handlers allowed
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();
```

### 2. Configure Route66 with InProcess routing

```csharp
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFor<CreateDinner>();
        inProcess.RegisterHandlersFor<GetDinner>();
        inProcess.RegisterHandlersFor<DinnerCreated>();
    });
});
```

### 3. Inject the routers and dispatch messages

```csharp
// Commands
var commandRouter = serviceProvider.GetRequiredService<ICommandRouter>();
await commandRouter.SendAsync(new CreateDinner(Guid.NewGuid()));

// Queries
var queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();
DinnerDetails details = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(new GetDinner(Guid.NewGuid()));

// Events
var eventRouter = serviceProvider.GetRequiredService<IEventRouter>();
await eventRouter.PublishAsync(new DinnerCreated(Guid.NewGuid()));
```

`IRoute66Router` combines all three interfaces and can be injected when a single dependency is preferred.

---

## Bulk registration via assembly scan

To route every message handled in an assembly automatically:

```csharp
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFromAssembly(typeof(CreateDinnerHandler).Assembly);
    });
});
```

`RegisterHandlersFromAssembly` scans for concrete classes that implement `ICommandHandler<>`, `IQueryHandler<,>` or `IEventHandler<>`, and registers an in-process route for each message type they handle. Message types with no handler in the assembly, such as commands handled by another service over a broker, are left unrouted so another transport can route them. The handlers still need to be registered in the container, as described above.

---

## Combining transports

Every transport adds its routes to one shared `Route66Router`, so transports can be mixed freely. `ICommandRouter`, `IEventRouter`, `IQueryRouter` and `IRoute66Router` all resolve to that router, which dispatches each message type to the transport it was routed to:

```csharp
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFor<CreateDinner>();
    });

    options.UseAzureServiceBus(connectionString, serviceBus =>
    {
        serviceBus.Send<MakeDinner>().To("make-dinner");
        serviceBus.Publish<DinnerIsReady>().To("dinner-is-ready");
    });
});
```

Calling `AddRoute66` more than once adds to the same router. Each message type can be routed by exactly one transport. Transports are created once, the first time the router is resolved.

Azure Service Bus serializes messages with System.Text.Json by default; set `serviceBus.Serializer` to use any other `IMessageSerializer`. Messages go out as CloudEvents; see [Message format](#message-format-cloudevents). All Service Bus options are in the [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md).

### RabbitMQ

```csharp
services.AddRoute66(options =>
{
    options.UseRabbitMq("amqp://user:password@localhost:5672/", rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");                          // queue
        rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");  // exchange, optional routing key
    });
});
```

- **Commands** are published through the default exchange straight to the named queue, as mandatory messages: if no queue receives the command, `SendAsync` throws `PublishException` (with `IsReturn` set) instead of the broker dropping it.
- **Events** are published to the named exchange. They are not mandatory, because an event with no bound queue simply has no subscribers.
- Publisher confirms are on, so `SendAsync`/`PublishAsync` complete only once the broker has accepted the message. Messages are persistent and go out as CloudEvents; see [Message format](#message-format-cloudevents).
- The connection opens on the first send, one per connection string, and is closed when the container is disposed. Each publish uses its own channel.
- Route66 doesn't declare queues, exchanges or bindings unless you ask it to with `EnsureCreated()`; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions).
- Set `rabbitMq.Serializer` to replace the default System.Text.Json serializer.

All RabbitMQ options are in the [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md).

The broker tests in `Late4dTrain.Route66.RabbitMq.Tests` are skipped unless `ROUTE66_RABBITMQ_CONNECTION_STRING` points at a broker, for example:

```sh
docker run -d --name route66-rabbitmq -p 5672:5672 -e RABBITMQ_DEFAULT_USER=route66 -e RABBITMQ_DEFAULT_PASS=route66 rabbitmq:4.4-alpine
ROUTE66_RABBITMQ_CONNECTION_STRING=amqp://route66:route66@localhost:5672/ dotnet test src/Route66.sln
```

The scheduling broker test needs RabbitMQ 4.4 or later.

---

## Configuration: appsettings.json and environment variables

Everything set up in code can come from configuration instead: `appsettings.json`, environment variables, user secrets, Azure Key Vault, or any other `IConfiguration` source. Code and configuration combine.

```csharp
builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 =>
{
    route66.UseInProcess();
    route66.UseAzureServiceBus();                       // settings and routes from Route66:AzureServiceBus
    route66.UseSagas(sagas =>
    {
        sagas.UseSqlServerStore();                      // from Route66:Sagas:SqlServer
        sagas.Add<CheckoutSaga, CheckoutState>()        // sagas are always defined in code
            .StartsWith<OrderPlaced>(message => message.OrderId);
    });
});
```

```json
{
  "Route66": {
    "Source": "https://late4dtrain.com/dinners",
    "MessageTypePrefix": "com.late4dtrain",
    "RememberHandledMessagesFor": "01:00:00",
    "MessageTypeAssemblies": [ "Late4dTrain.Dinners.Contracts" ],
    "InProcess": {
      "MessageTypes": [ "com.late4dtrain.get_menu" ]
    },
    "AzureServiceBus": {
      "ConnectionString": "Endpoint=sb://…;SharedAccessKeyName=…;SharedAccessKey=…",
      "MaxConcurrentMessages": 4,
      "EnsureCreated": true,
      "AnswerQueue": "dinners-answers",
      "QueryTimeout": "00:00:10",
      "Send":    [ { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" } ],
      "Publish": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events" } ],
      "Query":   [ { "MessageType": "com.late4dtrain.get_stock", "Queue": "stock-queries" } ],
      "Receive": [
        { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" },
        { "MessageType": "com.late4dtrain.order_placed", "Topic": "order-events", "Subscription": "kitchen" }
      ]
    },
    "Sagas": {
      "HandledMessageIdsToKeep": 100,
      "SqlServer": { "ConnectionString": "Server=…", "TableName": "Sagas", "EnsureCreated": true }
    }
  }
}
```

The same as environment variables, as a container or a CI pipeline sets them. Sections are joined with `__`, and list entries are numbered:

```sh
Route66__MessageTypePrefix=com.late4dtrain
Route66__AzureServiceBus__ConnectionString=Endpoint=sb://…
Route66__AzureServiceBus__Send__0__MessageType=com.late4dtrain.make_dinner
Route66__AzureServiceBus__Send__0__Queue=make-dinner
```

### Naming messages in configuration

A route's `MessageType` is the message's name on the wire: its CloudEvents `type`. That's its `[MessageType]` name, or the `MessageTypePrefix` and its class name in snake_case, or its full .NET name; see [Naming message types](#naming-message-types). The type also has to be one of these:
- a type with a handler registered (always the case for a message the application receives);
- a type in the entry assembly;
- a type in an assembly listed in `MessageTypeAssemblies`, or added in code with `route66.AddMessageTypesFrom(assembly)`. That's usually the shared contracts assembly holding the messages the application only sends.

**When names are resolved:** configured routes are resolved once `AddRoute66`'s callback has finished, so the `MessageTypePrefix` applies wherever it's set.

**Bad names:** a name that matches no type, or more than one, stops the application at startup, naming the setting.

### Settings

| Section | Settings | Same as in code |
|---|---|---|
| `Route66` | `Source`, `MessageTypePrefix`, `RememberHandledMessagesFor` (a `TimeSpan`, such as `01:00:00`), `MessageTypeAssemblies` | `Source`, `MessageTypePrefix`, `RememberHandledMessages(…)`, `AddMessageTypesFrom(…)` |
| `Route66:InProcess` | `MessageTypes`: names | `RegisterHandlersFor<T>()` |
| `Route66:AzureServiceBus` | `ConnectionString` (required), `MaxConcurrentMessages`, `AnswerQueue`, `QueryTimeout`, `EnsureCreated`; `Send` entries: `MessageType`, `Queue`; `Publish` entries: `MessageType`, `Topic`; `Query` entries: `MessageType`, `Queue`; `Receive` entries: `MessageType`, and `Queue`, or `Topic` and `Subscription` (not for a query) | [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md#configuration) |
| `Route66:RabbitMq` | `ConnectionString` (required), `MaxConcurrentMessages`, `QueryTimeout`, `EnsureCreated`; `Send` entries: `MessageType`, `Queue`; `Publish` entries: `MessageType`, `Exchange`, `RoutingKey`; `Query` entries: `MessageType`, `Queue`; `Receive` entries: `MessageType`, `Queue`, `BoundTo` (entries: `Exchange`, `BindingKey`) | [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md#configuration) |
| `Route66:Sagas` | `UnsentMessageResendInterval`, `HandledMessageIdsToKeep`, and a section for the store: `SqlServer`, `PostgreSql`, `MongoDb` or `AzureTables` | [Sagas guide](src/Late4dTrain.Route66.Sagas/README.md#configuration) |

### Rules

**Which methods read configuration:** only those not given a connection string.

| Method | Reads |
|---|---|
| `UseAzureServiceBus()` | `AzureServiceBus` |
| `UseRabbitMq()` | `RabbitMq` |
| A saga store's `Use…Store()` | Its subsection of `Sagas` |
| `UseInProcess()` and `UseSagas(…)` | Their sections, when `AddRoute66` was given configuration |

`UseAzureServiceBus(connectionString, …)`, `UseRabbitMq(connectionString, …)` and `UseSqlServerStore(connectionString, …)` are configured in code only. For a second namespace or broker, pass a section of your own, such as `route66.UseRabbitMq(configuration.GetSection("Route66:BillingRabbitMq"))`.

**Code comes second:**
- **Settings:** each method's callback runs after its settings are read, so code can change them.
- **Routes:** code's routes are added to configuration's. A message routed by both fails at startup, as two routes for one message always do.

**Mistakes fail at startup:** a misspelt or missing setting stops the application, naming the setting's path, such as `Route66:AzureServiceBus:Sned isn't a setting Route66 knows`.

**What stays in code:** handlers, saga definitions, serializers, and stores of your own.

**When values are read:** once, at startup. Editing `appsettings.json` while the application runs changes nothing until it restarts.

**Secrets:** keep connection strings out of `appsettings.json` in source control. Use environment variables, user secrets or Key Vault; configuration sources combine, so only the secret needs to live there.

## Scheduling

Commands and events can be scheduled for later delivery through the same routers, either after a delay or at a point in time:

```csharp
await commandRouter.ScheduleSendAsync(new SendReminder(dinnerId), TimeSpan.FromHours(1));
await commandRouter.ScheduleSendAsync(new SendReminder(dinnerId), dinner.StartsAt.AddHours(-2));

await eventRouter.SchedulePublishAsync(new DinnerIsReady(dinnerId), TimeSpan.FromMinutes(30));
```

- The task completes once the transport has accepted the message for later delivery, not when it has been handled.
- A time that has already passed delivers the message straight away. A negative delay throws `ArgumentOutOfRangeException`.
- A scheduled message takes the same route as an immediate one: the same transport, queue, topic or exchange.
- Queries can't be scheduled, because their caller waits for the result.
- Delays are measured with the `TimeProvider` registered in the container, or the system clock if there is none. In tests, register a `FakeTimeProvider` to move time on by hand.

Each transport holds the message until its time differently:

| Transport | How the message waits | Survives a restart | Requirements |
|---|---|---|---|
| [InProcess](src/Late4dTrain.Route66.InProcess/README.md#scheduling) | In the application's memory | No: messages still waiting at shutdown are dropped | None |
| [Azure Service Bus](src/Late4dTrain.Route66.AzureServiceBus/README.md#scheduling) | Service Bus scheduled messages | Yes | None; queues and topics both work |
| [RabbitMQ](src/Late4dTrain.Route66.RabbitMq/README.md#scheduling) | Delayed delivery in quorum queues | Yes | RabbitMQ 4.4 or later, and quorum queues. Other queue types deliver the message immediately. |

### Cancelling a scheduled message

Scheduling returns a `ScheduledMessage`. Store its `Id` with your own data, because cancelling usually happens later, from another request, instance or process:

```csharp
ScheduledMessage reminder = await commandRouter.ScheduleSendAsync(new SendReminder(reservation.Id), reservation.StartsAt.AddHours(-2));
reservation.ReminderId = reminder.Id;

// Later, when the reservation is cancelled:
bool withdrawn = await commandRouter.CancelScheduledSendAsync<SendReminder>(reservation.ReminderId);
```

`CancelScheduledPublishAsync<TEvent>` does the same for events. The type argument picks the route, the same way `SendAsync` does.

Cancelling is best effort. It returns `true` if the message was withdrawn before delivery. It returns `false` if the message was already delivered, the ID isn't known, or the transport can't withdraw scheduled messages. It doesn't throw in those cases, so moving a message type to another transport never breaks the code that cancels it.

| Transport | Can withdraw a scheduled message | The `Id` is |
|---|---|---|
| InProcess | Yes, until its handlers start | A GUID known only to the running application |
| Azure Service Bus | Yes, while Service Bus still holds it | Its Service Bus sequence number |
| RabbitMQ | No; always returns `false` | Its `message_id` |

**Handlers must still check that their work is needed.** Cancelling can't be relied on for correctness:
- It is impossible on RabbitMQ.
- On Service Bus, a cancel that arrives while the message is being enqueued may not stop it.
- In-process messages are lost on restart anyway.

So a handler for a scheduled message should check the current state when it runs, and do nothing if the work is no longer needed:

```csharp
public async Task HandleAsync(IMessageContext<SendReminder> context, CancellationToken cancellationToken = default)
{
    var reservation = await _reservations.FindAsync(context.Message.ReservationId, cancellationToken);
    if (reservation is null || reservation.IsCancelled)
    {
        return;   // no longer needed; nothing to do
    }

    await _notifications.SendReminderAsync(reservation, cancellationToken);
}
```

---

## Receiving from brokers

An application handles messages that arrive on a queue (or Service Bus subscription) with the same handlers it uses in-process. Each broker transport configures them alongside sending:

```csharp
services.AddRoute66(options =>
{
    options.UseRabbitMq(connectionString, rabbitMq =>
    {
        rabbitMq.Receive<MakeDinner>().From("make-dinner");               // a command, from its queue
        rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");  // an event, from a queue bound to its exchange
    });

    options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    {
        serviceBus.Receive<GuestArrived>().From("guest-arrived", "kitchen");   // an event, from a topic subscription
    });
});
```

- **Handlers:** a received command needs exactly one `ICommandHandler`, checked during `AddRoute66`. A received event goes to all of its `IEventHandler`s. A received query needs exactly one `IQueryHandler`, and its answer goes back to the application that asked; see [Queries over brokers](#queries-over-brokers).
- **Same path as in-process:** received messages run through the same handler pipeline as in-process dispatch: a DI scope per message, an `IMessageContext`, and the same conversation rules. A handler's context carries the message's own `id`, `correlationid` and `causationid` from the CloudEvent, so a conversation continues across the broker, and anything the handler sends carries it on.
- **Type names:** each message's CloudEvents `type` picks the .NET type, using the same naming rules as sending (see [Naming message types](#naming-message-types)). A queue only accepts the types configured to be received from it.
- **Hosting:** a hosted service starts receiving when the host starts and stops when it stops, after the messages being handled have finished. Run the application on the .NET Generic Host (or ASP.NET Core) to receive.
- **Concurrency:** each queue or subscription handles one message at a time unless `MaxConcurrentMessages` is raised on the transport's options.

What happens to each message:

| Outcome | Azure Service Bus | RabbitMQ |
|---|---|---|
| Handled | Completed | Acknowledged |
| A query: answered, or its handler threw | The answer, or the failure, is sent back; then completed | The answer, or the failure, is sent back; then acknowledged |
| Can never be handled: not a CloudEvent, an unknown type, a different content type, or data that can't be read | Dead-lettered, reason `Route66.Rejected`, with the cause as its description | Rejected without requeue: dead-lettered if the queue has a dead-letter exchange, dropped otherwise |
| A command's or event's handler throws | Abandoned, so it is delivered again; Service Bus dead-letters it after the queue's `MaxDeliveryCount` | Returned to the queue; a quorum queue dead-letters or drops it after its delivery limit |

### Messages delivered more than once

A broker can deliver a message more than once, under the same message ID. For example, if the connection drops just after a message's handlers finish, its acknowledgement is lost and the broker delivers it again. [Sagas](src/Late4dTrain.Route66.Sagas/README.md#consistency) always recognise and skip a message they've already handled. Ordinary handlers can do the same:

```csharp
services.AddStackExchangeRedisCache(redis => redis.Configuration = configuration.GetConnectionString("Redis"));
services.AddRoute66(options =>
{
    options.RememberHandledMessages(TimeSpan.FromHours(1));
    options.UseRabbitMq(connectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
});
```

**How it works:**
- **Remembering:** after a received message's handlers have all succeeded, its ID is remembered in the registered `IDistributedCache` for the given time.
- **Skipping:** a delivery of a remembered ID is settled as handled without running the handlers. It's logged (event 1003) and counted in `route66.skipped_messages`.
- **Failed handlers:** a message whose handler failed isn't remembered, so its redelivery runs the handlers again.

**Which cache:**
- **Any `IDistributedCache`:** Redis (`AddStackExchangeRedisCache`), SQL Server (`AddDistributedSqlServerCache`), Cosmos DB, or `AddDistributedMemoryCache()` for a single instance.
- **Shared between instances:** every instance of the application sees the same remembered IDs.
- **Shared between applications:** keys include the application's CloudEvents [source](#setting-the-source), so applications sharing a cache never skip each other's messages. Give each application its own `Source`.
- **Missing cache:** without an `IDistributedCache` registered, the application fails at startup with a message saying so.

**How long:** longer than the broker would take to deliver a message again. One hour comfortably covers the usual cases.

**If the cache can't be reached:** messages are still handled, as they would be without it, and a warning is logged (events 1004 and 1005). A cache outage never stops messages being processed.

**What it doesn't catch:** two deliveries of the same message handled at the very same moment, by different instances, both run, because the ID is only remembered once the handlers finish. That's rare, but a handler whose effects mustn't happen twice should still check, for example by recording `context.MessageId` in the same database transaction as its change.

**In-process messages** are never delivered twice, so they aren't checked.

To keep the IDs somewhere else, register your own `IHandledMessageStore` in place of `RememberHandledMessages`.

## Queries over brokers

A query can go to another application over Azure Service Bus or RabbitMQ, and `QueryAsync` returns its answer as if the handler were in-process. The asking application routes the query with `Query<T>().To(queue)`; the answering application receives it like any other message, with an ordinary `IQueryHandler`:

```csharp
// The front of house asks the bar over RabbitMQ, and the kitchen over Service Bus.
options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
{
    rabbitMq.Query<GetDrinks>().To("bar-queries");
});

options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
{
    serviceBus.AnswerQueue = "front-of-house-answers";
    serviceBus.Query<GetDishes>().To("kitchen-queries");
});

// In the bar:
options.UseRabbitMq(rabbitMqConnectionString, rabbitMq => rabbitMq.Receive<GetDrinks>().From("bar-queries"));
```

```csharp
IReadOnlyList<Drink> drinks = await queryRouter.QueryAsync<GetDrinks, IReadOnlyList<Drink>>(new GetDrinks());
```

**Where answers come back:**
- **RabbitMQ:** through direct reply-to. The asking application consumes the pseudo-queue `amq.rabbitmq.reply-to` on the channel it sends its queries on, and the broker hands each answer straight back to that channel. There's no queue to create, and nothing is left behind when the application stops.
- **Service Bus:** to `AnswerQueue`, a queue with sessions. Each instance of the asking application receives a session of its own, so instances can share the queue and each gets its own answers. `EnsureCreated()` creates it with sessions; created any other way, it needs `RequiresSession`. A query route without an `AnswerQueue` fails at `AddRoute66`.

**Timeouts:** `QueryAsync` waits up to the transport's `QueryTimeout`, 30 seconds by default, then throws `QueryTimeoutException`, a `TimeoutException`. The query expires from its queue at the same time (RabbitMQ's `expiration`, Service Bus's time to live), so it isn't answered after nobody is waiting. Cancelling `QueryAsync`'s token stops waiting at once.

**Failures:**
- **The handler throws:** its exception's type and message come back, and `QueryAsync` throws `QueryFailedException`, with `ErrorType`, `ErrorMessage` and `AnsweredBy`, the answering application's [source](#setting-the-source). The stack trace stays in the answering application's log (event 1006). The query isn't delivered again: it has been answered.
- **The answering application can't read the query, or doesn't receive it on that queue:** `QueryFailedException` too, with `ErrorType` `route66.rejected`, and the query is dead-lettered or rejected like any message that can never be handled.
- **Nothing receives from the queue:** the query times out.
- **The queue doesn't exist:** sending fails at once. RabbitMQ throws `PublishException`, because queries are mandatory; Service Bus throws a `ServiceBusException`.

**The answer** is a CloudEvent too:
- `type`: the query's type, followed by `.answered`, or `.failed` for a failure;
- `causationid`: the query's ID, which is how the asking application matches the answer to the caller waiting for it;
- `correlationid`: the query's conversation, which the answering handler runs in, as any received message's handler does;
- the data: the result, serialized with the answering application's serializer, or nothing for a null result. A failure's data is a `QueryFailure`: `ErrorType` and `Message`.

**Not skipped:** `RememberHandledMessages` never skips a query. One delivered again is answered again.

**Queues only:** queries are received from queues, never from topic subscriptions, where every subscription would answer.

## Creating queues, topics and subscriptions

In a developer environment, Route66 can create what the routes use when the application starts, so nothing has to be set up by hand first. Call `EnsureCreated()` on what `UseAzureServiceBus` or `UseRabbitMq` returns:

```csharp
services.AddRoute66(options =>
{
    options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    {
        serviceBus.Publish<DinnerIsReady>().To("dinner-events");
        serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
    }).EnsureCreated();

    options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");
        rabbitMq.Receive<MakeDinner>().From("make-dinner");
        rabbitMq.Receive<TableBooked>().From("kitchen-table-events").BoundTo("table-events", "table.*");
    }).EnsureCreated();
});
```

- **What's created:** only what's missing, before anything starts receiving. Service Bus gets queues, topics, subscriptions that only select the types received from them, and the `AnswerQueue`, with sessions. RabbitMQ gets quorum queues with dead-letter queues, topic exchanges, and bindings. Queries' queues are created on both sides: where they're sent, and where they're received.
- **What's left alone:** what already exists is never deleted or reconfigured.
- **Production:** it doesn't replace infrastructure code. In production, create the entities with Terraform or similar, and leave out `EnsureCreated()` so that the application doesn't need permission to create them.
- **Details:** see the [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md#creating-queues-topics-and-subscriptions) and the [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md#declaring-queues-exchanges-and-bindings). [Saga stores](src/Late4dTrain.Route66.Sagas/README.md#creating-the-schema) have an `EnsureCreated()` of their own.

---

## Logging

Route66 logs through `Microsoft.Extensions.Logging`, the same `ILogger` the rest of .NET uses. Its logs go wherever your application's go: the console, Serilog, NLog, Seq, Application Insights or OpenTelemetry. There's nothing to set up. Route66 uses the `ILoggerFactory` that `AddLogging` registers, and the Generic Host and ASP.NET Core call `AddLogging` for you. Without it, Route66 logs nothing.

**Categories:** everything Route66 logs is under `Late4dTrain.Route66`, one category per class, such as `Late4dTrain.Route66.AzureServiceBus.ServiceBusReceiveLoop`. One setting adjusts all of it:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Late4dTrain.Route66": "Warning"
    }
  }
}
```

**Levels:**

| Level | What's logged |
|---|---|
| Debug | Every message sent, published, scheduled or handled (with how long handling took), queries' answers sent and received, and sagas starting and finishing |
| Information | Receiving starting and stopping, entities `EnsureCreated()` created, messages skipped as already handled, and saga messages the resender recovered |
| Warning | Messages Route66 rejects or dead-letters, answers with nowhere to go or that can't be read, saga messages that couldn't be sent yet (they're kept and sent again), event queues bound to nothing, and an unreachable handled-message cache |
| Error | A handler failing on a received or scheduled message (for a query, its failure is also sent back), and receiving itself failing |

**The message's scope:** while a message's handlers run, Route66 opens a logging scope with four properties: `MessageType`, `MessageId`, `CorrelationId` and `CausationId`.
- **What carries it:** everything logged inside the scope, by Route66 or by your handlers' own `ILogger`s. So you can find a whole conversation's logs, across applications, by its `CorrelationId`.
- **How it shows:** each provider shows scopes its own way. Serilog and OpenTelemetry add them as properties; the console shows them when `IncludeScopes` is on.
- **Nesting:** an in-process message handled inside another message's handler nests its scope inside that handler's scope. The innermost scope is the message being handled.

**What's never logged:** message contents.
- **What is logged:** message IDs, .NET type names, queue, topic and exchange names, and saga names and keys. Don't use personal data, such as an email address, as a saga key.
- **Rejected messages:** the reason Route66 logs for a rejected message can include the serializer's error message. The default serializer's messages don't contain the data.

**Exceptions:** each exception is logged once, where Route66 deals with it:
- in a receive loop, which hands the message back to the broker to be delivered again;
- where a received query's handler fails, and the failure is sent back to the application that asked;
- in the in-process scheduler, where nobody awaits the handler;
- in the saga resender.

An exception that reaches your own code, such as a handler's exception thrown from an in-process `SendAsync`, is yours to log; Route66 doesn't log it as well.

**Without dependency injection:** `HandlerRunner`, the transports, receive loops, entity creators and the scheduler take an `ILogger` in their constructors.

### Log events

Every log has a stable event ID, so you can filter or alert on it. Each package has its own range: 1000–1999 for the core, 2000–2999 for in-process, 3000–3999 for Azure Service Bus, 4000–4999 for RabbitMQ and 5000–5999 for sagas. Categories are shown without the `Late4dTrain.Route66.` prefix.

| ID | Name | Level | Category | When |
|---|---|---|---|---|
| 1001 | `HandlingMessage` | Debug | `Handling.HandlerRunner` | A message's handlers are about to run |
| 1002 | `MessageHandled` | Debug | `Handling.HandlerRunner` | They finished, with `ElapsedMilliseconds` |
| 1003 | `MessageAlreadyHandled` | Information | `Receiving.ReceivedMessageProcessor` | A received message was skipped: this application already handled it |
| 1004 | `HandledMessageCheckFailed` | Warning | `Receiving.ReceivedMessageProcessor` | The handled-message store couldn't be read; the message is handled |
| 1005 | `HandledMessageNotRemembered` | Warning | `Receiving.ReceivedMessageProcessor` | A handled message couldn't be remembered; a redelivery would be handled again |
| 1006 | `QueryAnswerFailed` | Error | `Receiving.ReceivedMessageProcessor` | A received query's handler threw; the failure is sent back to the application that asked |
| 1007 | `QueryAnswered` | Debug | `Querying.PendingQueries` | A query sent over a broker got its answer, with `ElapsedMilliseconds` |
| 1008 | `AnswerNotExpected` | Debug | `Querying.PendingQueries` | An answer arrived for a query that had stopped waiting, usually because it timed out |
| 2001 | `MessageScheduled` | Debug | `InProcess.InProcessScheduler` | An in-process message was scheduled |
| 2002 | `ScheduledMessageCancelled` | Debug | `InProcess.InProcessScheduler` | It was cancelled before its handlers started |
| 2003 | `ScheduledMessageFailed` | Error | `InProcess.InProcessScheduler` | A scheduled message's handler threw |
| 2004 | `ScheduledMessagesDropped` | Warning | `InProcess.InProcessScheduler` | Scheduled messages were still waiting at shutdown, and were dropped |
| 3001 | `CommandSent` | Debug | `AzureServiceBus.ServiceBusCommandTransport` | A command was sent to its queue |
| 3002 | `EventPublished` | Debug | `AzureServiceBus.ServiceBusEventTransport` | An event was published to its topic |
| 3003 | `MessageScheduled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | A message was scheduled, with its sequence number |
| 3004 | `ScheduledMessageCancelled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | A scheduled message was cancelled |
| 3005 | `ScheduledMessageNotCancelled` | Debug | `AzureServiceBus.ServiceBus{Command,Event}Transport` | Cancelling found nothing to cancel |
| 3006 | `QuerySent` | Debug | `AzureServiceBus.ServiceBusQueryTransport` | A query was sent to its queue, naming the answer queue and session |
| 3007 | `AnswerSent` | Debug | `AzureServiceBus.ServiceBusReceiveLoop` | A received query's answer was sent to the asking application's answer queue |
| 3010 | `ReceivingStarted` | Information | `AzureServiceBus.ServiceBusReceiveLoop` | Receiving from a queue or subscription started |
| 3011 | `ReceivingStopped` | Information | `AzureServiceBus.ServiceBusReceiveLoop` | It stopped |
| 3012 | `MessageHandlingFailed` | Error | `AzureServiceBus.ServiceBusReceiveLoop` | A handler threw; the message is abandoned, to be delivered again |
| 3013 | `MessageDeadLettered` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A message that can never be handled was dead-lettered, with the reason |
| 3014 | `ReceivingFailed` | Error | `AzureServiceBus.ServiceBus{ReceiveLoop,AnswerReceiver}` | The Service Bus processor reported an error |
| 3015 | `AnswerNotSent` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A query was answered, but had no `ReplyTo` to send the answer to |
| 3016 | `ReceivingAnswersStarted` | Information | `AzureServiceBus.ServiceBusAnswerReceiver` | Receiving answers from the answer queue started, on the first query |
| 3017 | `UnreadableAnswer` | Warning | `AzureServiceBus.ServiceBusAnswerReceiver` | A message on the answer queue wasn't a CloudEvent, and was ignored |
| 3020 | `QueueCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | `EnsureCreated()` created a queue |
| 3021 | `TopicCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created a topic |
| 3022 | `SubscriptionCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created a subscription |
| 3023 | `SubscriptionRuleAdded` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It added a type rule to an existing subscription |
| 3024 | `AnswerQueueCreated` | Information | `AzureServiceBus.ServiceBusEntityCreator` | It created the answer queue, with sessions |
| 4001 | `CommandSent` | Debug | `RabbitMq.RabbitMqCommandTransport` | A command was sent to its queue |
| 4002 | `EventPublished` | Debug | `RabbitMq.RabbitMqEventTransport` | An event was published to its exchange |
| 4003 | `CommandScheduled` | Debug | `RabbitMq.RabbitMqCommandTransport` | A command was scheduled |
| 4004 | `EventScheduled` | Debug | `RabbitMq.RabbitMqEventTransport` | An event was scheduled |
| 4005 | `ScheduledMessageNotCancelled` | Debug | `RabbitMq.RabbitMq{Command,Event}Transport` | Cancelling was asked for; RabbitMQ can't withdraw a scheduled message |
| 4006 | `QuerySent` | Debug | `RabbitMq.RabbitMqQueryTransport` | A query was sent to its queue; its answer comes back by direct reply-to |
| 4007 | `AnswerSent` | Debug | `RabbitMq.RabbitMqReceiveLoop` | A received query's answer was sent to its `reply_to` |
| 4010 | `ReceivingStarted` | Information | `RabbitMq.RabbitMqReceiveLoop` | Consuming a queue started |
| 4011 | `ReceivingStopped` | Information | `RabbitMq.RabbitMqReceiveLoop` | It stopped |
| 4012 | `MessageHandlingFailed` | Error | `RabbitMq.RabbitMqReceiveLoop` | A handler threw; the message goes back to the queue |
| 4013 | `MessageRejected` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A message that can never be handled was rejected, with the reason |
| 4014 | `AnswerNotSent` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A query was answered, but had no `reply_to` to send the answer to |
| 4015 | `UnreadableAnswer` | Warning | `RabbitMq.RabbitMqQueryChannel` | A message that arrived as an answer wasn't a CloudEvent, and was ignored |
| 4020 | `QueueCreated` | Information | `RabbitMq.RabbitMqEntityCreator` | `EnsureCreated()` declared a queue and its dead-letter queue |
| 4021 | `ExchangeCreated` | Information | `RabbitMq.RabbitMqEntityCreator` | It declared an exchange |
| 4022 | `BindingCreated` | Debug | `RabbitMq.RabbitMqEntityCreator` | It bound a queue to an exchange |
| 4030 | `EventQueueNotBound` | Warning | `RabbitMq.RabbitMqEntityCreator` | It declared a queue for events but had nothing to bind it to |
| 5001 | `SagaStarted` | Debug | `Sagas.SagaRunner` | A saga started |
| 5002 | `SagaFinished` | Debug | `Sagas.SagaRunner` | A saga finished |
| 5003 | `MessageAlreadyHandled` | Information | `Sagas.SagaRunner` | A saga skipped a message it had already handled |
| 5004 | `NoSagaRunning` | Information | `Sagas.SagaRunner` | A message for a saga that isn't running was ignored |
| 5005 | `SagaChangedMeanwhile` | Debug | `Sagas.SagaRunner` | Another message changed the saga first; the step runs again |
| 5006 | `StepMessagesNotSent` | Warning | `Sagas.SagaRunner` | A step was saved but its messages couldn't be sent yet; they're kept with the saga |
| 5010 | `UnsentMessagesResent` | Information | `Sagas.SagaUnsentMessageResender` | The resender sent a saga's leftover messages |
| 5011 | `ResendingFailed` | Warning | `Sagas.SagaUnsentMessageResender` | Sending them failed; it tries again later |
| 5012 | `LookingForUnsentMessagesFailed` | Error | `DependencyInjection.SagaUnsentMessageResendService` | Searching the store for leftover messages failed |

Saga steps used to log under the saga's own class. They now log under `Sagas.SagaRunner`, with the saga's name in `SagaName`.

## Tracing and metrics

Route66 records traces and metrics with .NET's `ActivitySource` and `Meter`, following the OpenTelemetry [semantic conventions for messaging](https://opentelemetry.io/docs/specs/semconv/messaging/). OpenTelemetry, or anything else that listens to them, picks them up without an adapter:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Route66Telemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(Route66Telemetry.MeterName));
```

Both names are `Late4dTrain.Route66`. Nothing is recorded unless something listens, so it costs next to nothing otherwise.

### Spans

| Span | Kind | Covers |
|---|---|---|
| `send {queue or topic}`, `schedule {queue or topic}` | Producer | A Service Bus send or schedule, including a query and its answer |
| `publish {destination}` | Producer | A RabbitMQ publish, immediate or scheduled, including a query and its answer |
| `process {destination}` | Consumer | A received message, from its arrival until it's settled |
| `handle {message type}` | Internal | A message's handlers running, whether the message arrived in-process or from a broker |

**Across the broker:**
- **Carried in the message:** the send span's W3C trace context travels in the message as the CloudEvents `traceparent` and `tracestate` attributes; see [Message format](#message-format-cloudevents).
- **Continued by the receiver:** the receiver's process span continues that trace, so one trace shows a message from its send to its handlers, across applications.
- **Other senders:** this works for messages from other senders too, in any language, as long as they set those attributes.

**Parent or link:**
- **Default:** a process span that starts outside any other span is the child of the sender's span.
- **Inside another span:** a process span that starts inside another span (for example when the Service Bus or RabbitMQ client library's own tracing is on) becomes that span's child instead, with a link to the sender's span. That's what the conventions recommend.

**Handle spans** are children of the process span. For an in-process message, they're children of the span the message was sent from. For a scheduled in-process message, they're still children of the span it was scheduled from, even though they run later.

**Destination names:**

| Broker | Sending | Processing |
|---|---|---|
| Service Bus | The queue or topic | The queue or topic, with `messaging.destination.subscription.name` for a subscription |
| RabbitMQ | `{exchange}:{routing key}`. A command or a query, through the default exchange, is just its queue. An answer is `amq.rabbitmq.reply-to`, with `messaging.destination.temporary`. | `{exchange}:{routing key}:{queue}`, leaving out empty parts, and the queue when it equals the routing key |

**Attributes:**
- **All messaging spans:**
  - `messaging.system`: `servicebus` or `rabbitmq`;
  - `messaging.operation.name`: `send`, `schedule`, `publish` or `process`;
  - `messaging.operation.type` and `messaging.destination.name`;
  - `messaging.message.id`: the CloudEvents `id`;
  - `messaging.message.conversation_id`: the correlation ID;
  - `cloudevents.event_id`, `cloudevents.event_source`, `cloudevents.event_type` and `cloudevents.event_spec_version`.
- **Service Bus process spans:** `messaging.servicebus.message.delivery_count` and `messaging.servicebus.message.enqueued_time`.
- **RabbitMQ spans:** `messaging.rabbitmq.destination.routing_key`, and on process spans `messaging.rabbitmq.message.delivery_tag`.
- **Handle spans:** `route66.message.type`, `route66.message.kind` (`command`, `event` or `query`), `route66.message.id`, `route66.message.correlation_id` and `route66.message.causation_id`.

**Failures:** a failed span gets status `Error`, an `exception` event and `error.type`:
- **A handler or the broker threw:** the exception's type;
- **The message can never be handled and was rejected or dead-lettered:** `route66.rejected`.

**Message contents are never put in spans.** A span's status description and `exception` event carry an exception's message, which comes from your handler or the broker's client library.

### Metrics

| Instrument | Type | Unit | Attributes | Measures |
|---|---|---|---|---|
| `messaging.client.sent.messages` | Counter | `{message}` | `messaging.system`, `messaging.operation.name`, `messaging.operation.type`, `messaging.destination.name`, `error.type` | Messages handed to a broker: every send, publish and schedule |
| `messaging.client.operation.duration` | Histogram | `s` | The same | How long each of those took |
| `messaging.client.consumed.messages` | Counter | `{message}` | `messaging.system`, `messaging.operation.name`, `messaging.operation.type`, `messaging.destination.name`, `messaging.destination.subscription.name` | Messages received from a broker |
| `messaging.process.duration` | Histogram | `s` | The same, and `error.type` | How long processing a received message took, until it was settled |
| `route66.handler.duration` | Histogram | `s` | `route66.message.type`, `route66.message.kind`, `error.type` | How long a message's handlers took, in-process or received |
| `route66.query.duration` | Histogram | `s` | `route66.message.type`, `messaging.system`, `messaging.destination.name`, `error.type` | How long a query sent over a broker took, from sending it to reading its answer; `error.type` is `QueryTimeoutException`'s or `QueryFailedException`'s full name when it failed |
| `route66.skipped_messages` | Counter | `{message}` | `route66.message.type`, `route66.skip_reason` (`already_handled`) | Received messages skipped because the application had already handled them; see [Messages delivered more than once](#messages-delivered-more-than-once) |
| `route66.saga.conflicts` | Counter | `{conflict}` | `route66.saga.name` | Saga steps run again because another message changed the saga first |
| `route66.saga.skipped_messages` | Counter | `{message}` | `route66.saga.name`, `route66.saga.skip_reason` (`already_handled` or `not_running`) | Messages a saga skipped |

- **Rejections and failures:** count `messaging.process.duration` measurements by `error.type`:
  - `route66.rejected` counts messages rejected or dead-lettered;
  - an exception type counts messages handed back to the broker to be delivered again.
- **Buckets:** the histograms advise the bucket boundaries the conventions recommend, from 5 ms to 10 s.
- **One meter per service provider:** where `AddMetrics()` registered an `IMeterFactory`, Route66 creates its meter through it, so separate service providers in one process keep their measurements apart. The Generic Host and ASP.NET Core call `AddMetrics()` for you.
- **Saga keys aren't attributes:** they'd make too many distinct values.

**Without dependency injection:** `HandlerRunner`, the transports and the receive loops take a `Route66Metrics`, defaulting to `Route66Metrics.Shared`.

**Your own transport:** `MessageSendTelemetry.RecordAsync` and `MessageProcessTelemetry.Start` record the same spans and metrics the built-in transports do.

**Stability:** OpenTelemetry's messaging conventions are still marked Development. If they rename something, Route66 will follow.

## Message format (CloudEvents)

Broker transports send every message as a [CloudEvents 1.0](https://github.com/cloudevents/spec/blob/main/cloudevents/spec.md) event in binary content mode: the body is the serialized message, and the event attributes travel as message properties. Consumers can read them with any CloudEvents library, in any language, without knowing Route66 or .NET type names.

| Attribute | Value | Azure Service Bus | RabbitMQ |
|---|---|---|---|
| `specversion` | `1.0` | `cloudEvents_specversion` | `cloudEvents_specversion` |
| `id` | A new GUID for every send | `cloudEvents_id` and `MessageId` | `cloudEvents_id` and `message_id` |
| `source` | `Source`, see below | `cloudEvents_source` | `cloudEvents_source` |
| `type` | The message type name, see below | `cloudEvents_type` | `cloudEvents_type` and `type` |
| `time` | When the message was sent, in UTC | `cloudEvents_time`, an AMQP timestamp | `cloudEvents_time`, an RFC 3339 string; also `timestamp`, in whole seconds |
| `datacontenttype` | The serializer's `ContentType`, e.g. `application/json` | `ContentType` | `content_type` |
| `correlationid` | The conversation's correlation ID; see [Correlation and causation](#correlation-and-causation) | `cloudEvents_correlationid` and `CorrelationId` | `cloudEvents_correlationid` and `correlation_id` |
| `causationid` | The id of the message being handled when this one was sent; left out otherwise | `cloudEvents_causationid` | `cloudEvents_causationid` |
| `traceparent` | The W3C trace context of the span that sent the message; left out when nothing was traced | `cloudEvents_traceparent` | `cloudEvents_traceparent` |
| `tracestate` | Its W3C trace state, when there is one | `cloudEvents_tracestate` | `cloudEvents_tracestate` |

- On Service Bus, the `cloudEvents_` names are application properties, as the CloudEvents [AMQP binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) specifies. Setting `MessageId` too means [duplicate detection](https://learn.microsoft.com/azure/service-bus-messaging/duplicate-detection) works on queues and topics that have it turned on.
- RabbitMQ speaks AMQP 0-9-1, which has no CloudEvents binding, so it uses the same names as headers. RabbitMQ's own properties are set as well, for tools that read those.
- `correlationid` and `causationid` come from the CloudEvents [Correlation extension](https://github.com/cloudevents/spec/blob/main/cloudevents/extensions/correlation.md).
- When receiving, both prefixes the AMQP binding allows are read, `cloudEvents_` and `cloudEvents:`, so CloudEvents from other producers can be received too. A message without `correlationid` starts its own conversation.
- `traceparent` and `tracestate` come from the CloudEvents [Distributed Tracing extension](https://github.com/cloudevents/spec/blob/main/cloudevents/extensions/distributed-tracing.md). They let the receiver continue the sender's trace, whatever sent the message; see [Tracing and metrics](#tracing-and-metrics). The Service Bus and RabbitMQ client libraries add trace headers of their own when their tracing is on, and those are left alone.

### Naming message types

The `type` attribute is the message's contract name. CloudEvents recommends a reverse-DNS prefix, such as `com.late4dtrain.dinner_is_ready`. Each message type sent through a broker is named by the first of these that applies:

| | Set with | `DinnerIsReady` is sent as |
|---|---|---|
| 1 | `[MessageType("…")]` on the message type | `com.late4dtrain.dinner.ready.v1` |
| 2 | `MessageTypePrefix` in `AddRoute66`: the prefix, then the class name in snake_case | `com.late4dtrain.dinner_is_ready` |
| 3 | Neither: the full .NET name, without the assembly | `Dinners.Events.DinnerIsReady` |

Set the prefix once, like `Source`:

```csharp
services.AddRoute66(options =>
{
    options.MessageTypePrefix = "com.late4dtrain";
    // transports…
});
```

The prefix names every message type without having to touch each class, but the name still follows the class: renaming `DinnerIsReady` changes what consumers receive. For contracts that must outlive refactoring, or that carry a version, name the type explicitly. The attribute overrides the prefix:

```csharp
[MessageType("com.late4dtrain.dinner.ready.v1")]
public sealed record DinnerIsReady(Guid DinnerId) : IEvent;
```

- The class name loses its namespace, so `Orders.Created` and `Invoices.Created` would both be `com.late4dtrain.created`. Two message types sent through brokers can't share a name. Route66 checks this when the router is built, and asks you to name one of them with `[MessageType]`. In-process messages are never named, so they can't clash.
- Acronyms and digits stay together: `HTTPDinnerRequested` becomes `http_dinner_requested`, and `DinnerIsReadyV2` becomes `dinner_is_ready_v2`.
- The attribute isn't inherited, because a derived message is a different message type.

### Setting the source

`source` identifies the application that sent a message; together with `id`, it identifies the message uniquely. Set it once, in any `AddRoute66` call:

```csharp
services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    // transports…
});
```

Without it, the entry assembly's name is used as a relative URI. CloudEvents recommends an absolute URI, so set it for anything beyond local development.

### Correlation and causation

Every message has three IDs, all set by Route66 rather than declared on the message type:
- an ID of its own;
- a correlation ID shared by every message in one conversation;
- a causation ID naming the message that led to it.

| A message sent | `correlationid` | `causationid` |
|---|---|---|
| While a handler runs | The handled message's correlation ID | The handled message's ID |
| Inside `MessageScope.BeginConversation(id)` | `id` | None |
| Anywhere else | Its own ID: it starts a new conversation | None |

Continuing the conversation needs no explicit action. It works however the handler sends: through its context, through an injected `IEventRouter`, or from a service several calls deeper:

```csharp
public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
{
    // make dinner…
    await context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
    // DinnerIsReady carries MakeDinner's correlation ID, and MakeDinner's ID as its causation ID.
}
```

- **How:** while a handler runs, its message is the current `MessageScope`, which flows through `await`. `MessageScope.Current` lets code that isn't a handler read the conversation, for example to add it to log entries.
- **Where it doesn't flow:** the scope doesn't reach work started elsewhere, such as a background queue drained by a hosted service. Send through the handler's context instead, because the context restores the conversation itself.
- **Entry points:** to join a conversation that started outside the application, for example one named by an incoming HTTP header, begin it explicitly:
  ```csharp
  using (MessageScope.BeginConversation(correlationIdFromRequest))
  {
      await commandRouter.SendAsync(new MakeDinner(dinnerId));
  }
  ```
- **Scheduled messages** join the conversation they were scheduled from, not the one current when they're delivered.
- **In-process IDs:** in-process messages get IDs too. They never leave the process, so outside it they appear only as the cause of the broker messages they lead to.

### Custom serializers

`IMessageSerializer.ContentType` is sent as `datacontenttype`, so a custom serializer must return its media type there, for example `application/x-protobuf`. Receiving uses its `DeserializeAsync`, and rejects a message whose `datacontenttype` is a different media type.

---

## Routing constraints and error behaviour

| Scenario | Result |
|---|---|
| Command or query with no registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Command or query with more than one registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Event with no registered handlers | Route is created; `PublishAsync` completes silently |
| Event with multiple registered handlers | All handlers are invoked sequentially |
| Dispatching a message type with no registered **route** | `InvalidOperationException` thrown at dispatch time |
| Scheduling with a negative delay | `ArgumentOutOfRangeException` thrown when scheduling |
| Cancelling with a `null` ID | `ArgumentNullException` thrown when cancelling |
| Cancelling a message that can't be withdrawn | `false` returned; nothing thrown |
| Same message type routed by more than one transport | `InvalidOperationException` thrown at `AddRoute66` time |
| Two brokered message types with the same type name | `InvalidOperationException` thrown when the router is first resolved |
| A query sent over a broker gets no answer within `QueryTimeout` | `QueryTimeoutException` (a `TimeoutException`) thrown from `QueryAsync` |
| A query sent over a broker fails in the answering application | `QueryFailedException` thrown from `QueryAsync`, with the answering handler's error type and message |
| A Service Bus query route without an `AnswerQueue` | `InvalidOperationException` thrown at `AddRoute66` time |

Error messages follow the pattern:

```
No route found for command type <FullName>
No route found for query type <FullName>
No route found for event type <FullName>
Multiple command handlers registered for command type <FullName>. Exactly one handler is required.
Multiple query handlers registered for query type <FullName>. Exactly one handler is required.
Message types <FullName> and <FullName> are both named "<type name>". Give one of them its own name with [MessageType].
Multiple routes registered for command type <FullName>. Exactly one route is required.
```

---

## Running the tests

Tests that need a real broker, database or Azure service are skipped unless an environment variable points at one:

| Variable | Tests |
|---|---|
| `ROUTE66_RABBITMQ_CONNECTION_STRING` | RabbitMQ broker tests (RabbitMQ 4.4 or later) |
| `ROUTE66_SERVICEBUS_CONNECTION_STRING` | Service Bus namespace tests (Standard tier, with the Manage claim) |
| `ROUTE66_SQLSERVER_CONNECTION_STRING`, `ROUTE66_POSTGRESQL_CONNECTION_STRING`, `ROUTE66_MONGODB_CONNECTION_STRING`, `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | The saga stores' tests |

The **Integration tests** GitHub workflow runs all of them.
- **Containers:** RabbitMQ, PostgreSQL, MongoDB and, if chosen, SQL Server run as containers on the runner.
- **Azure:** [Terraform](deploy/azure/terraform/README.md) creates a Service Bus namespace and storage account for the run, and destroys them afterwards.
- **Starting it:** it's started by hand from the Actions tab, and needs a one-off Azure sign-in setup, described with the Terraform.

## Releasing

Each component is released on its own, with its own [semantic version](https://semver.org), by pushing a tag `<component>/v<version>` on `main`:

```sh
git tag rabbitmq/v1.4.0
git push origin rabbitmq/v1.4.0
```

| Component | Packages | Depends on |
|---|---|---|
| `core` | `Late4dTrain.Route66.Core`, `.Serialization.SystemTextJson`, `.Extensions.Microsoft.DependencyInjection` | |
| `inprocess` | `Late4dTrain.Route66.InProcess`, `.InProcess.Extensions.Microsoft.DependencyInjection` | `core` |
| `servicebus` | `Late4dTrain.Route66.AzureServiceBus`, `.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `core` |
| `rabbitmq` | `Late4dTrain.Route66.RabbitMq`, `.RabbitMq.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas` | `Late4dTrain.Route66.Sagas`, `.Sagas.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas-sqlserver`, `sagas-postgresql`, `sagas-mongodb`, `sagas-azuretables` | `Late4dTrain.Route66.Sagas.SqlServer`, `.PostgreSql`, `.MongoDb`, `.AzureTableStorage` | `sagas`, `core` |

A prerelease is tagged the same way, such as `core/v1.3.0-beta.1`. Each project names its component in its project file (`<Route66Component>`), and the release reads the table above from there.

**What the Release workflow does** (`.github/workflows/release.yml`):

1. **Plans** the release with `build/release.py`. It stops before anything costs money if:
   - the tag isn't on `main`;
   - a component this one depends on has never been released;
   - such a component has changed since its last release (README changes aside);
   - this is a stable release but a component it depends on was last released as a prerelease.
2. **Tests** everything against real services, with the [Integration tests workflow](#running-the-tests). Nothing is published unless every test passes.
3. **Packs** the component's packages at the tag's version, each with:
   - its README and description;
   - Source Link and a symbols package (`.snupkg`);
   - the components it depends on at their latest released versions.

   The packed versions are then checked, and so is that those dependency versions are already on nuget.org.
4. **Publishes** to nuget.org with [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): the workflow's OIDC token is exchanged for an API key valid for one hour, so no key is stored anywhere. Re-running it skips packages that are already published.

**When a dependency has changed:** release it first. If a change to `core` is needed by `rabbitmq`, tag `core/v1.3.0`, wait for it to publish, then tag `rabbitmq/v1.4.0`, whose packages then depend on core 1.3.0. Releasing `rabbitmq` while `core` has unreleased changes fails at the plan, because its packages would otherwise depend on a `core` that doesn't contain what they need.

**Trying it locally:**

```sh
python3 build/release.py plan rabbitmq/v1.4.0      # what would be released, with which versions
dotnet pack src/Late4dTrain.Route66.RabbitMq -c Release -p:Route66Versions="core=1.2.0 rabbitmq=1.4.0" -o artifacts
python3 build/release.py verify rabbitmq/v1.4.0 artifacts
```

### One-time setup

1. **On nuget.org:** open your user menu, choose Trusted Publishing, and add a policy with:
   - Repository Owner: `late4dtrain`;
   - Repository: `route66`;
   - Workflow File: `release.yml`;
   - Environment: `nuget`.

   The policy's owner (you or an organisation) is the owner of the packages. You can also reserve the `Late4dTrain.Route66` ID prefix, so nobody else can publish under it.
2. **In GitHub:**
   - **Environment:** create the environment `nuget`. Give it required reviewers if a person should approve each publish.
   - **Secret:** add `NUGET_USER`, the nuget.org profile name (not the email address) that owns the policy.
3. **Azure:** the test step needs the same Azure secrets as the Integration tests workflow; see [deploy/azure/terraform](deploy/azure/terraform/README.md#setting-up-the-workflow).
4. **SQL Server tests (optional):** set the repository variable `ROUTE66_RELEASE_SQL_SERVER` to `true` to run them before each release. Running them means accepting [the SQL Server container's licence terms](https://go.microsoft.com/fwlink/?linkid=857698).

**Licence:** the repository has no licence yet, so the packages would be published without one, and nobody could legally use them. The package check warns about this on every release. Choose a licence, then either:
- set `<PackageLicenseExpression>`, such as `MIT`, in `src/Directory.Build.props`; or
- add a `LICENSE` file and point `<PackageLicenseFile>` at it.

## Project structure

```
Late4dTrain.Route66.Core/
  Abstractions/
    Messages/     IMessage, ICommand, IEvent, IQuery<TResult>
    Handlers/     ICommandHandler<>, IEventHandler<>, IQueryHandler<,>, IMessageContext<>, IQueryContext<>
    Routers/      ICommandRouter, IEventRouter, IQueryRouter, IRoute66Router
    Serializer/   IMessageSerializer
    Transport/    ICommandTransport, IEventTransport, IQueryTransport
  Messaging/
    MessageEnvelope.cs          A message ready to send, described by its CloudEvents attributes
    MessageEnvelopeFactory.cs   Builds the envelope: id, source, type, time, correlation and causation
    CloudEventAttributes.cs     CloudEvents attribute names and the AMQP binding's cloudEvents_ prefix
    MessageTypeAttribute.cs     [MessageType("…")], the stable name a message type is sent under
    MessageTypeNames.cs         Resolves that name: the attribute, else prefix + snake_case class name, else the full .NET name
    MessageContext.cs           IMessageContext<T>: the message, its IDs, and routing that continues the conversation
    QueryContext.cs             IQueryContext<T>: the query, its IDs, and further queries
    MessageMetadata.cs          A message's ID, correlation ID and causation ID, and the rules for a new message's
    MessageScope.cs             The current conversation, flowing with async calls; BeginConversation for entry points
    ScheduledMessage.cs         What scheduling returns: the ID to cancel with, and the delivery time
    AmqpCloudEventReader.cs     Reads a CloudEvent back from AMQP-style properties, with either binding prefix
  Handling/
    HandlerRunner.cs            Runs a message's handlers in a DI scope with a context; shared by in-process and receiving
  Diagnostics/
    Route66Telemetry.cs         The ActivitySource and Meter names to collect, both "Late4dTrain.Route66"
    Route66Metrics.cs           The instruments, one set per service provider through IMeterFactory
    MessageSendTelemetry.cs     A broker transport's producer span and send metrics
    MessageProcessTelemetry.cs  A receive loop's consumer span, joining the sender's trace, and processing metrics
    MessageHandlingTelemetry.cs The handle span, logging scope, handling logs and route66.handler.duration
  Logging/
    CoreLog.cs                  The core's log events (1000–1999), source-generated with [LoggerMessage]
    MessageLogScope.cs          The logging scope around a message's handlers: MessageType, MessageId, CorrelationId, CausationId
  Receiving/
    ReceivedMessageProcessor.cs Turns a received CloudEvent back into a message and runs its handlers, or answers a query
    ReceiveResult.cs            Handled, or rejected with a reason, and a query's answer
    ReceivableMessages.cs       What a broker can deliver: commands, events and queries
  Querying/
    PendingQueries.cs           The queries sent over a broker that are waiting for their answers, matched by causation ID
    QueryAnswers.cs             How an answer is typed: the query's type and .answered or .failed
    QueryFailure.cs             A failed answer's data: the error type and message
    Query{Failed,Timeout}Exception.cs   What QueryAsync throws when the answer is a failure, or doesn't come in time
    QueryTypes.cs               Recognises query types at run time, and their result types
  Routing/
    Route66Router.cs          The single router; dispatches each message type to its transport

Late4dTrain.Route66.Serialization.SystemTextJson/
  SystemTextJsonMessageSerializer.cs   Default IMessageSerializer for broker transports

Late4dTrain.Route66.InProcess/
  InProcess{Command,Query,Event}Transport.cs   Resolve handlers from a new DI scope per dispatch and hand them a context, inside the message's scope
  InProcessScheduler.cs                        Holds scheduled messages in memory and dispatches them when they're due

Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/
  Route66ServiceCollectionExtensions.cs   AddRoute66, in code or from configuration; registers the router once
  Route66Builder.cs                       Extended by each transport's Use… method; Add*Route; Source; MessageTypePrefix;
                                          WhenConfigured and GetMessageType for configured routes
  Route66ConfigurationExtensions.cs       Reading a package's section: unknown and missing settings fail with their path
  Route66RouteRegistry.cs                 Internal; collects routes, the source and the prefix, and builds the router
  Route66ServiceProviderExtensions.cs     GetEnvelopeFactoryFor, which broker transports use to name their message types up front

Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection/
  InProcessRoute66BuilderExtensions.cs    UseInProcess
  Route66InProcessOptions.cs              RegisterHandlersFor, RegisterHandlersFromAssembly

Late4dTrain.Route66.Core.Tests/
  MessageContextTests.cs
  MessageScopeTests.cs
  MessageEnvelopeFactoryTests.cs
  MessageTypeNamesTests.cs
  PendingQueriesTests.cs
  QueryAnsweringTests.cs
  Route66EnvelopeSettingsTests.cs
  Fixtures/

Late4dTrain.Route66.InProcess.Tests/
  InProcessAssemblyScanTests.cs
  InProcessCommandRegistrationTests.cs
  InProcessEventRegistrationTests.cs
  InProcessMessageContextTests.cs
  InProcessQueryRegistrationTests.cs
  InProcessSchedulingTests.cs
  Fixtures/
    InProcessAssemblyScanFixture.cs
    InProcessCommandRegistrationFixture.cs
    InProcessEventRegistrationFixture.cs
    InProcessMessageContextFixture.cs
    InProcessQueryRegistrationFixture.cs
    InProcessSchedulingFixture.cs

Late4dTrain.Route66.Sagas/
  ISagaHandler.cs, ISagaContext.cs   A saga's steps and what they receive
  ISagaStateStore.cs                 The store contract: conditional inserts, updates and deletes
  InMemorySagaStateStore.cs          The store for tests and local development
  SagaRunner.cs                      Finds, runs and saves a step, retrying on conflicts and sending held messages after saving
  SagaMessageHandlers.cs             A saga's part in dispatch, as an ordinary command or event handler

Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/
  SagaRoute66BuilderExtensions.cs    UseSagas
  Route66SagaOptions.cs              The store, and Add<TSaga, TState>
  SagaRegistration.cs                StartsWith, ContinuesWith, Named

Late4dTrain.Route66.Sagas.{SqlServer,PostgreSql,MongoDb,AzureTableStorage}/
  *SagaStateStore.cs                 The store, with its table script or table creation
  *SagaStoreOptions.cs               Connection string and table or collection names
  *SagaStoreExtensions.cs            Use…Store on Route66SagaOptions

Late4dTrain.Route66.InProcess.Tests.Scanning/
  ScanTargets.cs              Messages and handlers in their own assembly for the assembly-scan tests
```

Outside `src`:

```
build/release.py                          Plans and checks a release from its tag; see Releasing
.github/workflows/integration-tests.yml   Every test against real services, by hand or before a release
.github/workflows/release.yml             Releases a component's packages to nuget.org from a <component>/v<version> tag
deploy/azure/terraform/                   The Azure resources the integration tests use
demo/                                     Runnable demos, one for each transport and one mixing them; see demo/README.md
```
