# Route66

Route66 is a message routing library for .NET that decouples message senders from their handlers via a transport abstraction. Each message type is routed to one transport: handled in the same process, or sent through Azure Service Bus or RabbitMQ as a CloudEvent. This document covers the shared concepts and the Direct setup.

## Start here

| I want to… | Read or run |
|---|---|
| Send a first message without infrastructure | [Direct console example](src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md#dispatch-a-command) |
| Connect a command, event and query | [Define the contracts](src/Late4dTrain.Route66.Core/README.md) and [register the application](src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md) |
| Use a broker | [Service Bus worker](src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) or [RabbitMQ subscriber](src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) |
| Complete or cancel a saga | [Decide inside the handler](src/Late4dTrain.Route66.Sagas/README.md#finish-or-cancel-from-a-handler) or [map a final event](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#automatic-completion-and-cancellation) |
| Skip redeliveries and commit application data | [Standalone durable inbox](src/Late4dTrain.Route66.Inbox/README.md) · [MongoDB sessions](src/Late4dTrain.Route66.Inbox.MongoDb/README.md) |
| Commit application data and messages together | [Ordinary handler outbox](src/Late4dTrain.Route66.Outbox/README.md) · [MongoDB sessions](src/Late4dTrain.Route66.Outbox.MongoDb/README.md) |
| Run a complete application | [Demo setup and project guides](demo/README.md), including a [mixed workflow](demo/mixed/README.md) using all three transports |
| Verify a change | [Build and test the solution](#running-the-tests) |

**On this page**

| | |
|---|---|
| **Getting started** | [Packages](#packages) · [Installing](#installing) · [Message types](#message-types) · [Handlers](#handlers) · [Registration](#registration) |
| **Sending and receiving** | [Combining transports](#combining-transports) · [Scheduling](#scheduling) · [Receiving from brokers](#receiving-from-brokers) · [Recoverability](#handler-retries-and-recoverability) · [Queries over brokers](#queries-over-brokers) · [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions) |
| **Settings** | [Configuration: appsettings.json and environment variables](#configuration-appsettingsjson-and-environment-variables) |
| **Operating it** | [Logging](#logging) · [Tracing and metrics](#tracing-and-metrics) · [Message format (CloudEvents)](#message-format-cloudevents) · [Routing constraints and error behaviour](#routing-constraints-and-error-behaviour) |
| **Working on it** | [Testing your handlers](#testing-your-handlers) · [Running the tests](#running-the-tests) · [Releasing](#releasing) · [Project structure](#project-structure) |

## Packages

| Package | Description |
|---|---|
| [`Late4dTrain.Route66.Core`](src/Late4dTrain.Route66.Core/README.md) | Message, handler, router and transport contracts, dispatch and receive processing |
| [`Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md) | `AddRoute66`, shared configuration and handler registration |
| [`Late4dTrain.Route66.Direct`](src/Late4dTrain.Route66.Direct/README.md) | Dispatch and schedule work in the same process |
| [`Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md) | `UseDirect` and local route declarations |
| [`Late4dTrain.Route66.Serialization.SystemTextJson`](src/Late4dTrain.Route66.Serialization.SystemTextJson/README.md) | Default broker message serializer and contract compatibility |
| [`Late4dTrain.Route66.AzureServiceBus`](src/Late4dTrain.Route66.AzureServiceBus/README.md) | Queues, topics, subscriptions and query replies |
| [`Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) | `UseAzureServiceBus`, entity setup and hosted receivers |
| [`Late4dTrain.Route66.RabbitMq`](src/Late4dTrain.Route66.RabbitMq/README.md) | Queues, exchanges, bindings and query replies |
| [`Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) | `UseRabbitMq`, topology and hosted consumers |
| [`Late4dTrain.Route66.Sagas`](src/Late4dTrain.Route66.Sagas/README.md) | Lifecycle decisions, retries, buffered messages and in-memory storage |
| [`Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection`](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md) | `UseSagas`, lifecycle mappings and store setup |
| Durable saga stores | [SQL Server](src/Late4dTrain.Route66.Sagas.SqlServer/README.md) · [PostgreSQL](src/Late4dTrain.Route66.Sagas.PostgreSql/README.md) · [MongoDB](src/Late4dTrain.Route66.Sagas.MongoDb/README.md) · [Azure Tables](src/Late4dTrain.Route66.Sagas.AzureTableStorage/README.md) |
| [`Late4dTrain.Route66.Inbox`](src/Late4dTrain.Route66.Inbox/README.md) | Durable receipts for ordinary handlers with SQL Server, PostgreSQL and an in-memory test store |
| [`Late4dTrain.Route66.Inbox.MongoDb`](src/Late4dTrain.Route66.Inbox.MongoDb/README.md) | Optional MongoDB inbox store and session |
| [`Late4dTrain.Route66.Outbox`](src/Late4dTrain.Route66.Outbox/README.md) | Transactional receipts and pending sends for ordinary handlers, SQL Server, PostgreSQL and in-memory tests |
| [`Late4dTrain.Route66.Outbox.MongoDb`](src/Late4dTrain.Route66.Outbox.MongoDb/README.md) | Optional MongoDB driver, transaction session and outbox store |

## Installing

To build against this checkout, add project references as the [demos](demo/README.md) do. For example, from an application directory next to the `route66` checkout, run the following for the in-memory saga example.

```sh
dotnet add reference ../route66/src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection
dotnet add reference ../route66/src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection
dotnet add package Microsoft.Extensions.DependencyInjection
```

When using a feed that contains the [released packages](#releasing), install the DI package for each component you need. For example, an application using Direct and RabbitMQ can install these two packages.

```sh
dotnet add package Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection
dotnet add package Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection
```

| To | Install | It brings |
|---|---|---|
| Handle messages in the same process | `Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection` | `.Direct`, `.Core`, `.Extensions.Microsoft.DependencyInjection` |
| Send and receive over Azure Service Bus | `Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `.AzureServiceBus`, `.Serialization.SystemTextJson`, and the core packages |
| Send and receive over RabbitMQ | `Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` | `.RabbitMq`, `.Serialization.SystemTextJson`, and the core packages |
| Run sagas, with state in memory | `Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection` | `.Sagas` and the core packages |
| Keep saga state in a database | `Late4dTrain.Route66.Sagas.SqlServer`, `.Sagas.PostgreSql`, `.Sagas.MongoDb` or `.Sagas.AzureTableStorage` | the sagas packages, and the store's driver |
| Commit a receipt with SQL writes | `Late4dTrain.Route66.Inbox` plus your SQL driver | Core, DI and hosting abstractions |
| Commit a receipt with MongoDB writes | `Late4dTrain.Route66.Inbox.MongoDb` | The inbox package and MongoDB driver |
| Commit messages with ordinary handler writes | `Late4dTrain.Route66.Outbox` plus your SQL driver | Core, DI and hosting abstractions |
| Commit messages with MongoDB writes | `Late4dTrain.Route66.Outbox.MongoDb` | The outbox package and MongoDB driver |

The `.Extensions.Microsoft.DependencyInjection` packages hold the `AddRoute66` and `Use…` methods. The packages beneath them — `Late4dTrain.Route66.Core`, `.Direct`, `.AzureServiceBus`, `.RabbitMq`, `.Sagas` — are the transports and abstractions themselves, for referencing from a project that shouldn't depend on a container, such as one that only defines messages and handlers.

**Which .NET:** the libraries target `netstandard2.1`, so they run on .NET Core 3.0 and later, including .NET 5 through .NET 10, and on Mono 6.4 and later. They don't run on .NET Framework, which never supported .NET Standard 2.1.

**What they depend on:** the `Microsoft.Extensions.*` abstractions at 8.0.x, so an application on .NET 8 or later uses its own versions without being held back. Besides those:

| Package | Also depends on |
|---|---|
| `Late4dTrain.Route66.Core` | `System.Diagnostics.DiagnosticSource` 9.0.x, `Microsoft.Bcl.TimeProvider` |
| `Late4dTrain.Route66.Serialization.SystemTextJson`, `.Sagas`, `.Outbox` | `System.Text.Json` 8.0.x |
| `Late4dTrain.Route66.AzureServiceBus` | `Azure.Messaging.ServiceBus` 7.18.x |
| `Late4dTrain.Route66.RabbitMq` | `RabbitMQ.Client` 7.2.x |
| `Late4dTrain.Route66.Sagas.SqlServer` | `Microsoft.Data.SqlClient` 5.2.x |
| `Late4dTrain.Route66.Sagas.PostgreSql` | `Npgsql` 8.0.x |
| `Late4dTrain.Route66.Sagas.MongoDb`, `.Inbox.MongoDb`, `.Outbox.MongoDb` | `MongoDB.Driver` 3.13.x |
| `Late4dTrain.Route66.Sagas.AzureTableStorage` | `Azure.Data.Tables` 12.13.x |

**Versions:** each component is versioned on its own, so `Late4dTrain.Route66.RabbitMq` and `Late4dTrain.Route66.Core` don't share a version number. A transport package depends on the `core` version it was built against, and NuGet resolves that for you. See [Releasing](#releasing) for which packages make up each component.

**A container is required.** Route66 resolves handlers through `IServiceScopeFactory`, so it needs `Microsoft.Extensions.DependencyInjection` or another container that implements those abstractions. Receiving from a broker also needs the .NET Generic Host, or ASP.NET Core, to start and stop the receive loops; without one, see the per-transport guides for the `Ensure…CreatedAsync` and receive-loop methods you can call yourself.

### Namespaces

Route66's types sit under `Late4dTrain.Route66`, not under `Microsoft.Extensions.*`, so `AddRoute66` needs a `using` of its own:

```csharp
using Late4dTrain.Route66.DependencyInjection;   // AddRoute66, UseDirect, UseAzureServiceBus, UseRabbitMq, UseSagas
using Late4dTrain.Route66.Abstractions.Messages; // ICommand, IEvent, IQuery<TResult>, IMessage
using Late4dTrain.Route66.Abstractions.Handlers; // ICommandHandler<>, IEventHandler<>, IQueryHandler<,>, IMessageContext<>, IQueryContext<>
using Late4dTrain.Route66.Abstractions.Routers;  // ICommandRouter, IEventRouter, IQueryRouter, IRoute66Router
```

And, where you need them:

| Namespace | Holds |
|---|---|
| `Late4dTrain.Route66.Messaging` | `MessageScope`, `ScheduledMessage`, `[MessageType]`, `MessageContext<>`, `MessageMetadata` |
| `Late4dTrain.Route66.Querying` | `QueryTimeoutException`, `QueryFailedException`, `QueryFailure` |
| `Late4dTrain.Route66.Receiving` | `IHandledMessageStore` |
| `Late4dTrain.Route66.Diagnostics` | `Route66Telemetry`, for the `ActivitySource` and `Meter` names |
| `Late4dTrain.Route66.Sagas` | Lifecycle saga handlers, `ISagaContext<,>`, `ISagaStateStore` |
| `Late4dTrain.Route66.Inbox` | `IInboxSession`, `IInboxStore`, `IInboxTransaction`, `InboxMaintenance` |
| `Late4dTrain.Route66.Inbox.MongoDb` | `IMongoDbInboxSession`, `MongoDbInboxStore` |
| `Late4dTrain.Route66.Outbox` | `IOutboxSession`, `IOutboxStore`, `OutboxDispatcher` |
| `Late4dTrain.Route66.Outbox.MongoDb` | `IMongoDbOutboxSession`, `MongoDbOutboxStore` |
| `Late4dTrain.Route66.Serialization.SystemTextJson` | `SystemTextJsonMessageSerializer` |

---

## Message types

All messages implement `IMessage`, an empty marker interface: a message carries only its own data. Its ID, correlation ID and causation ID travel alongside it. With Direct, they travel on the handler's context; on a broker they are CloudEvents attributes. See [Correlation and causation](#correlation-and-causation).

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
- `IMessageContext` is also an `IRoute66Router`. A command or event handler can send, publish, query, schedule and cancel through it without injecting a router. Each message still goes to the transport its type is routed to, so Direct, Azure Service Bus and RabbitMQ routes can be mixed freely.
- `IQueryContext` can only run other queries, because answering a query shouldn't change anything.

Commands don't return a result, which keeps their handlers the same whether a command is handled directly or sent over a broker.

**Cancellation.** Direct passes the caller’s token to the handler. Handlers should observe it and pass it to asynchronous operations. Broker handlers receive a local token from the receiver. Cancelling a remote `QueryAsync` stops the caller waiting and raises `OperationCanceledException`. The remote handler may still finish. [Saga cancellation](src/Late4dTrain.Route66.Sagas/README.md#what-a-terminal-call-commits) is a separate business decision.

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
        return Task.FromResult(new DinnerDetails(context.Query.DinnerId, "direct"));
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

Direct keeps `Receive<TMessage>()` for local routes and handler registration. Pair `WithHandler<THandler>()` only with `Receive`; it registers the selected handler as transient. `Send<TCommand>()`, `Publish<TEvent>()`, and `Query<TQuery>()` declare route intent, while `ScheduleSend<TCommand>()` and `SchedulePublish<TEvent>()` make scheduled intent visible. These operation declarations do not register handlers. `ScheduleSend` and `Send` share one command route; `SchedulePublish` and `Publish` share one event route, so either route supports immediate and scheduled dispatch. A saga mapping already registers its own handler adapter, so its Direct route uses `Receive<T>()` without `WithHandler`.

```csharp
services.AddRoute66(route66 =>
  route66.UseDirect(direct =>
  {
      direct.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>();
      direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
      // Both handlers receive every DinnerCreated event in this process.
      direct.Receive<DinnerCreated>()
          .WithHandler<DinnerCreatedAuditHandler>()
          .WithHandler<DinnerCreatedProjectionHandler>();

      direct.Send<CreateDinner>();
      direct.ScheduleSend<CreateDinner>();
      direct.Query<GetDinner>();
      direct.Publish<DinnerCreated>();
      direct.SchedulePublish<DinnerCreated>();
  }));
```

Broker receives use `WithHandler` before their source methods: `serviceBus.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>().From("orders")`, or `rabbitMq.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>().From("orders")`. Broker receives declare incoming messages; their outgoing routes use `Send`, `Publish`, and `Query` with explicit destinations.

All transports use the application's shared handler collection. Grouping a declaration under one transport makes configuration clear, but does not restrict that handler to arrivals from that transport. A repeated automatic registration of the same typed handler is added once; distinct command/query handlers still fail the exactly-one check.

### 1. Add handlers to the DI container

For custom lifetimes, factories, decorators, or configuration-only receive routes, register handlers directly in DI. Register command and query handlers before calling `AddRoute66`, which checks that each has exactly one once its configuration has finished, so the order of the `Use…` calls inside it doesn't matter. Event handlers are resolved when the event is published, so they can be registered at any point.

Each dispatch attempt resolves its handlers in a fresh DI scope. All subscribers to an event share one `IMessageContext` and the same scoped dependencies, such as a `DbContext`, for that attempt.

**What counts as a handler.** The check looks for registrations whose service type is exactly the closed handler interface, so a few otherwise reasonable registrations don't count:

| Registration | Counts | What happens |
|---|---|---|
| `AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>()` | Yes | The normal case; any lifetime works |
| `AddTransient<CreateDinnerHandler>()` | No | `No command handler registered for command type …` at `AddRoute66` |
| `AddTransient(typeof(ICommandHandler<>), typeof(Handler<>))` | No | Open generics aren't matched: same error |
| The same handler registered twice | Counts twice | `Multiple command handlers registered…` at `AddRoute66`. For an *event*, nothing complains and the handler runs twice per publish. |
| `AddKeyedTransient<ICommandHandler<CreateDinner>, …>("k")` | No | Dispatch uses unkeyed services. Register an unkeyed handler as well or registration fails. |

```csharp
// Commands — exactly one handler required
services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();

// Queries — exactly one handler required
services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

// Events — zero or more handlers allowed
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedProjectionHandler>();
```

### 2. Configure Route66 with Direct routing

```csharp
services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Send<CreateDinner>();
        direct.Query<GetDinner>();
        direct.Publish<DinnerCreated>();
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

### What `AddRoute66` registers

| Service | Lifetime | Notes |
|---|---|---|
| `IRoute66Router`, `ICommandRouter`, `IEventRouter`, `IQueryRouter` | Singleton | All four resolve to the same `Route66Router` |
| `HandlerRunner` | Singleton | Runs a message's handlers in a scope of their own |
| `MessageEnvelopeFactory` | Singleton | Builds the CloudEvent for broker transports |
| `Route66Metrics` | Singleton | One set of instruments per service provider |
| Each transport's connections, senders and receive loops | Singleton | See the transport guides |
| Your handlers and sagas | Whatever you registered | Resolved per message, from a new scope |

The routers are safe to use from several threads at once, and can be injected into singletons and hosted services. The routes are fixed when the router is first resolved, so nothing is added after startup.

**Calling `AddRoute66` more than once** adds to the same router. Each call rechecks the command and query handler counts for all registered local and receive routes. An additional event subscriber is valid. A second command handler, including a saga adapter, fails registration.

---

---

## Combining transports

Declare each Direct outgoing route with `Send<T>()`, `Publish<T>()`, or `Query<T>()`. This keeps messages intended for a broker out of the Direct route set in mixed setups.

Every transport adds its routes to one shared `Route66Router`, so transports can be mixed freely. `ICommandRouter`, `IEventRouter`, `IQueryRouter` and `IRoute66Router` all resolve to that router, which dispatches each message type to the transport it was routed to:

```csharp
services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Send<CreateDinner>();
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
    options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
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

The [RabbitMQ test guide](src/Late4dTrain.Route66.RabbitMq.Tests/README.md) covers running against an isolated broker. The scheduling test requires RabbitMQ 4.4 or later.

---

## Configuration: appsettings.json and environment variables

Use `IConfiguration` for supported routes and settings. Register handlers, sagas, custom serializers and custom stores in code. The example assumes the application has registered its command and query handlers, a distributed cache and the contracts assembly. Supply `Route66__AzureServiceBus__ConnectionString` and `Route66__Sagas__SqlServer__ConnectionString` privately through the environment or another configuration provider.

```csharp
builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), route66 =>
{
    route66.UseDirect();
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
    "Direct": {
      "MessageTypes": [ "com.late4dtrain.get_menu" ]
    },
    "AzureServiceBus": {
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
      "SqlServer": { "TableName": "Sagas", "EnsureCreated": true }
    }
  }
}
```

For instance, configure the message prefix and first Service Bus send route with these environment variables. Use `__` between sections and zero-based list indexes.

```sh
Route66__MessageTypePrefix=com.late4dtrain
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
| `Route66:Recoverability` | `Enabled`, `MaxRetries`, `InitialDelay`, `MaxDelay`, `BackoffMultiplier`, `JitterRatio`, `OnExhaustion` | [`UseRecoverability(…)`](#handler-retries-and-recoverability) |
| `Route66:Direct` | `MessageTypes`: names | `Send<T>()`, `Publish<T>()`, or `Query<T>()` for code-based routes |
| `Route66:AzureServiceBus` | `ConnectionString` (required), `MaxConcurrentMessages`, `AnswerQueue`, `QueryTimeout`, `EnsureCreated`; `Send` entries: `MessageType`, `Queue`; `Publish` entries: `MessageType`, `Topic`; `Query` entries: `MessageType`, `Queue`; `Receive` entries: `MessageType`, and `Queue`, or `Topic` and `Subscription` (not for a query) | [Azure Service Bus guide](src/Late4dTrain.Route66.AzureServiceBus/README.md#configuration) |
| `Route66:RabbitMq` | `ConnectionString` (required), `MaxConcurrentMessages`, `QueryTimeout`, `EnsureCreated`; `Send` entries: `MessageType`, `Queue`; `Publish` entries: `MessageType`, `Exchange`, `RoutingKey`; `Query` entries: `MessageType`, `Queue`; `Receive` entries: `MessageType`, `Queue`, `BoundTo` (entries: `Exchange`, `BindingKey`) | [RabbitMQ guide](src/Late4dTrain.Route66.RabbitMq/README.md#configuration) |
| `Route66:Sagas` | `UnsentMessageResendInterval`, `HandledMessageIdsToKeep`, and a section for the store: `SqlServer`, `PostgreSql`, `MongoDb` or `AzureTables` | [Sagas guide](src/Late4dTrain.Route66.Sagas/README.md#configuration) |
| `Route66:Inbox` | `EnsureCreated`, `CleanupInterval`, `Retention`, `BatchSize` | [`UseInbox`](src/Late4dTrain.Route66.Inbox/README.md) |
| `Route66:Outbox` | `EnsureCreated`, `PollInterval`, `RetryDelay`, `LeaseDuration`, `Retention`, `BatchSize` | [`UseOutbox`](src/Late4dTrain.Route66.Outbox/README.md#settings-and-provisioning) |

### Rules

**Which methods read configuration:** only those not given a connection string.

| Method | Reads |
|---|---|
| `UseAzureServiceBus()` | `AzureServiceBus` |
| `UseRabbitMq()` | `RabbitMq` |
| A saga store's `Use…Store()` | Its subsection of `Sagas` |
| `UseDirect()` and `UseSagas(…)` | Their sections, when `AddRoute66` was given configuration |

`UseAzureServiceBus(connectionString, …)`, `UseRabbitMq(connectionString, …)` and `UseSqlServerStore(connectionString, …)` are configured in code only. For a second namespace or broker, pass a section of your own, such as `route66.UseRabbitMq(configuration.GetSection("Route66:BillingRabbitMq"))`.

**Code comes second:**
- **Settings:** each method's callback runs after its settings are read, so code can change them.
- **Routes:** code's routes are added to configuration's. A message routed by both fails at startup, as two routes for one message always do.

**Mistakes fail at startup:** a misspelt or missing setting stops the application, naming the setting's path, such as `Route66:AzureServiceBus:Sned isn't a setting Route66 knows`.

**One mistake that doesn't:** a misspelt *section* is ignored rather than reported. `Route66:AzureServiceBuss` or `Route66:RabbitMQ` holds no value of its own, so the check at the `Route66` level skips it, and `UseAzureServiceBus()` then reads an empty section and adds no routes. The application starts and routes nothing, and the first send fails with `No route found for…`. Only the settings directly under `Route66` are checked by name; inside a transport's section, every key is.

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
| [Direct](src/Late4dTrain.Route66.Direct/README.md#scheduling) | In the application's memory | No: messages still waiting at shutdown are dropped | None |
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
| Direct | Yes, until its handlers start | A GUID known only to the running application |
| Azure Service Bus | Yes, while Service Bus still holds it | Its Service Bus sequence number |
| RabbitMQ | No; always returns `false` | Its `message_id` |

**Handlers must still check that their work is needed.** Cancelling can't be relied on for correctness:
- It is impossible on RabbitMQ.
- On Service Bus, a cancel that arrives while the message is being enqueued may not stop it.
- Direct messages are lost on restart anyway.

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

The send and receive routes belong to the applications that send and receive the message. A scheduled send or publish uses the same outgoing route and arrives at the same receiver as an immediate one.

### Send a command, now or later

The ordering API sends `MakeDinner` to the kitchen's queue and can schedule the same command through that route:

```csharp
services.AddRoute66(options =>
{
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Send<MakeDinner>().To("make-dinner"));
});

await commandRouter.SendAsync(new MakeDinner(dinnerId));
await commandRouter.ScheduleSendAsync(new MakeDinner(nextDinnerId), TimeSpan.FromMinutes(5));
```

The kitchen is a separate application, with its own receive route:

```csharp
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<MakeDinner>().WithHandler<CookDinnerHandler>().From("make-dinner")));
```

### Publish an event to multiple applications

The kitchen publishes `DinnerIsReady` to a topic. Immediate and scheduled publications use this same topic route:

```csharp
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Publish<DinnerIsReady>().To("dinner-events")));

await eventRouter.PublishAsync(dinnerIsReady);
await eventRouter.SchedulePublishAsync(laterDinnerIsReady, TimeSpan.FromMinutes(5));
```

Each independent application gets its own subscription. These examples are separate projects or services; each subscription receives a copy of every published event:

```csharp
// Order board service
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
            .From("dinner-events", "order-board")));

// Notifications service or pod
services.AddRoute66(options =>
    options.UseAzureServiceBus(connectionString, serviceBus =>
        serviceBus.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
            .From("dinner-events", "notifications")));
```

An application handles broker messages with the same handler interfaces it uses for Direct messages. The receive route selects the queue or subscription; event handlers registered for that message run when a copy arrives.

- **Handlers:** a received command needs exactly one `ICommandHandler`, checked during `AddRoute66`. A received event goes to all of its `IEventHandler`s. A received query needs exactly one `IQueryHandler`, and its answer goes back to the application that asked; see [Queries over brokers](#queries-over-brokers).
- **Same handler path** — Brokered messages and Direct dispatch share the handler pipeline. Each attempt has its own DI scope and context. The message’s `id`, `correlationid` and `causationid` come from the CloudEvent and preserve the conversation across the broker.
- **Type names:** each message's CloudEvents `type` picks the .NET type, using the same naming rules as sending (see [Naming message types](#naming-message-types)). A queue only accepts the types configured to be received from it.
- **Hosting:** a hosted service starts receiving when the host starts and stops when it stops, after the messages being handled have finished. Run the application on the .NET Generic Host (or ASP.NET Core) to receive.
- **Concurrency:** each queue or subscription handles one message at a time unless `MaxConcurrentMessages` is raised on the transport's options.

The following table describes the default behavior. See [handler retries and recoverability](#handler-retries-and-recoverability) for configurable backoff and failure actions.

| Outcome | Azure Service Bus | RabbitMQ |
|---|---|---|
| Handled | Completed | Acknowledged |
| A query succeeds, or its handler throws an ordinary exception | The answer or failure is sent back; then completed | The answer or failure is sent back; then acknowledged |
| Can never be handled: not a CloudEvent, an unknown type, a different content type, or data that can't be read | Dead-lettered, reason `Route66.Rejected`, with the cause as its description | Rejected without requeue: dead-lettered if the queue has a dead-letter exchange, dropped otherwise |
| A command's or event's handler throws | Abandoned, so it is delivered again; Service Bus dead-letters it after the queue's `MaxDeliveryCount` | Returned to the queue; a quorum queue dead-letters or drops it after its delivery limit |
| A handler throws `DeadLetterMessageException` | Dead-lettered immediately, with the exception message as the description | Rejected without requeue. RabbitMQ dead-letters it if the queue has a dead-letter exchange and drops it otherwise. |

When a message can't succeed if retried, throw `DeadLetterMessageException` from its handler:

```csharp
using Late4dTrain.Route66.Receiving;

throw new DeadLetterMessageException("This order has already been refunded.");
```

For a permanently rejected query, Route66 tries to send a failure reply. If it cannot create or publish that reply, Route66 logs a warning and still rejects the original delivery. The caller may time out. A failure to send a normal query result or an ordinary handler error still triggers redelivery. Direct dispatch has no broker to settle, so the exception reaches its caller.

### Messages delivered more than once

A broker can redeliver a message after a lost acknowledgement. [Sagas](src/Late4dTrain.Route66.Sagas/README.md#duplicate-delivery) skip steps whose producer source and message ID are still remembered by the active record. Once the record and any separate duplicate protection are gone, a repeated start can create a new saga.

For ordinary handlers, choose a [durable inbox](#standalone-durable-inbox) to protect database writes against concurrent deliveries and restarts. The [outbox](#transactional-outbox-for-ordinary-handlers) also protects outgoing messages. A shared cache provides best-effort duplicate detection for broker deliveries.

**Events shared with sagas.** A committed inbox or outbox receipt skips the ordinary callbacks and saga lifecycle steps. Route66 can retry pending sends from the original delivery in saga registration order. It uses the delivery identity saved with the messages, so a duplicate cancellation cannot cancel a replacement saga at the same key. [Recovery](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) also works after a restart with durable stores.

**Broker cache selection** depends on the handlers for the delivery.

| Handlers | Behavior with `RememberHandledMessages` |
|---|---|
| Only ordinary handlers protected by the inbox | The inbox receipt decides whether to run them. Route66 bypasses cache reads and writes. |
| Ordinary and saga subscribers sharing an inbox or outbox event | Route66 bypasses the cache so an old entry cannot hide pending work. |
| Only saga adapters, on a contract selected by `UseInbox` or `UseOutbox` | The cache remains active. On a miss, built-in stores check for receipts left by earlier subscribers. A match permits only recovery of pending sends. |
| Other brokered commands and events, including ordinary outbox handlers without sagas | The cache can suppress a repeated delivery. |

For example, register a shared cache on a RabbitMQ receiver.

```csharp
services.AddStackExchangeRedisCache(redis => redis.Configuration = configuration.GetConnectionString("Redis"));
services.AddRoute66(options =>
{
    options.RememberHandledMessages(TimeSpan.FromHours(1));
    options.UseRabbitMq(connectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
});
```

**For deliveries that use the cache**
- After all handlers succeed, Route66 remembers the producer's CloudEvents `source` and `id` together in the registered `IDistributedCache` for the given time. Different producers can reuse the same ID. Messages without a source share the empty source.
- A cache hit skips handler callbacks and can still trigger recovery of saved saga messages. Route66 logs the hit (event 1003) and counts it in `route66.skipped_messages`. Handlers and logs still see the original message ID.
- **Failed handlers:** a message whose handler failed isn't remembered, so its redelivery runs the handlers again.

**Which cache:**
- **Any `IDistributedCache`:** Redis (`AddStackExchangeRedisCache`), SQL Server (`AddDistributedSqlServerCache`), Cosmos DB, or `AddDistributedMemoryCache()` for a single instance.
- **Shared between instances:** every instance of the application sees the same remembered IDs.
- **Shared between applications:** keys include the application's CloudEvents [source](#setting-the-source), so applications sharing a cache never skip each other's messages. Give each application its own `Source`.
- **Missing cache:** without an `IDistributedCache` registered, the first thing to resolve the store fails with a message saying so. That's a broker receive loop, so it happens when the host starts, not during `AddRoute66`. An application that calls `RememberHandledMessages` but receives from no broker never resolves it, and so never fails.

**How long:** longer than the broker would take to deliver a message again. One hour comfortably covers the usual cases.

**Upgrading from ID-only duplicate detection.** The new cache keys use a separate namespace. Older entries lack the producer's source, so Route66 ignores them and lets them expire. A message first processed before the upgrade can run again if redelivered during the transition. Custom `IHandledMessageStore` implementations now receive an opaque 64-character key derived from both fields in the existing `messageId` parameter.

**If the cache can't be reached:** messages are still handled, as they would be without it, and a warning is logged (events 1004 and 1005). A cache outage never stops messages being processed.

**Concurrent deliveries.** Two instances can both start handling the same delivery before either has saved its cache entry. If an effect must happen only once, record a stable business operation key in the same transaction as the change. Different producers may reuse a `MessageId`.

**Queries aren't checked either.** A query delivered again is handled and answered again, because the application that asked is waiting for an answer and a skipped query would never get one.

**Direct dispatch** bypasses the broker cache. Application retries and saga resends can still invoke a handler again.

To keep the IDs somewhere else, register your own `IHandledMessageStore` in place of `RememberHandledMessages`. Don't do both: `RememberHandledMessages` removes any `IHandledMessageStore` already registered, and it runs from configuration (`RememberHandledMessagesFor`) before the `AddRoute66` callback, so a store registered before `AddRoute66` is dropped without a word. Register yours inside the callback, after any configuration has been applied.

## Handler retries and recoverability

Retries are **opt-in**. Without a policy, Route66 runs the handler once per delivery and leaves the existing [transport failure behavior](#receiving-from-brokers) in place. Configure the application that **handles** the message. You can start with a single contract whose effects are safe to repeat.

```csharp
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Recoverability;

services.AddRoute66(routes =>
{
    routes.UseRecoverability<PlaceOrder>(retry =>
    {
        retry.MaxRetries = 3;
        retry.InitialDelay = TimeSpan.FromMilliseconds(200);
        retry.BackoffMultiplier = 2;
        retry.MaxDelay = TimeSpan.FromSeconds(2);
        retry.JitterRatio = 0.25;
        retry.ShouldRetry = error => error is TimeoutException or System.IO.IOException;
        retry.OnExhaustion = RetryExhaustionAction.DeadLetter;
    });

    // Keep the application's handler and transport registrations here or in another AddRoute66 call.
});
```

A timeout in this example permits **four attempts** including the original. Before the three retries, the base delays are 200, 400 and 800 ms. Independent jitter spreads them over 150–250, 300–500 and 600–1,000 ms. Success ends the sequence immediately. A failure outside the predicate stops it immediately.

### Defaults and configuration

Call `routes.UseRecoverability()` for application-wide defaults, or pass `AddRoute66(configuration.GetSection("Route66"), ...)` a `Recoverability` section. The following values are the defaults **when enabled**.

```json
{
  "Route66": {
    "Recoverability": {
      "Enabled": true,
      "MaxRetries": 3,
      "InitialDelay": "00:00:00.100",
      "MaxDelay": "00:00:10",
      "BackoffMultiplier": 2,
      "JitterRatio": 0.2,
      "OnExhaustion": "DeadLetter"
    }
  }
}
```

- `MaxRetries` counts additional attempts and must be nonnegative. Zero applies the final action on the first failure. Set `Enabled` to `false` to use ordinary transport behavior without applying a policy.
- Retry number `n` starts at 1. The base delay is `min(MaxDelay, InitialDelay × BackoffMultiplier^(n - 1))`. Route66 multiplies it by a random factor from `1 - JitterRatio` to `1 + JitterRatio`, then caps the result at `MaxDelay`. Jitter still varies the delay at the cap.
- Use `InitialDelay` of zero for immediate retries. Delays must satisfy `0 ≤ InitialDelay ≤ MaxDelay ≤ 4,294,967,294 ms`. The finite multiplier must be at least 1. A multiplier of 1 and zero jitter give fixed delays. `JitterRatio` must be finite and between 0 and 1.
- `UseRecoverability(options => ...)` can override settings in the same configuration section. Across `AddRoute66` calls the last default wins. Each `UseRecoverability<TMessage>` starts with independent defaults and takes precedence for its exact mapped contract. The last registration of that contract wins. For example, `routes.UseRecoverability<PaymentCaptured>(p => p.Enabled = false)` excludes an event from global retries.
- `ShouldRetry` is a code-only, thread-safe predicate. By default all ordinary handler failures qualify. Returning false or throwing from the predicate treats the original failure as permanent. Explicit `DeadLetterMessageException` and cancellation bypass the policy.

### What happens after failure

| Dispatch | `DeadLetter` or a permanent failure | `TransportDefault` after exhausting retryable failures |
|---|---|---|
| Direct | The original exception reaches the caller. Scheduled work logs its failure. | Same |
| Service Bus command or event | Dead-letter with `Route66.Rejected` and the last error message | Abandon for broker redelivery |
| RabbitMQ command or event | Reject without requeue. Configure a dead-letter exchange to keep the delivery. | Reject with requeue |
| Brokered query | Attempt a failure reply with the original error type and message, then permanently reject the request | Send a failure reply and complete or acknowledge the request |

Each retry uses a fresh DI scope with the **same message object, ID, correlation and causation**. Treat the payload as immutable. Event fan-out starts from the first subscriber again. A successful subscriber can therefore run more than once. Keep effects idempotent. A saga step already completed in this local dispatch is skipped, even if its terminal record was deleted. A failed saga step reloads state and stays bound to the instance it observed. See [saga consistency](src/Late4dTrain.Route66.Sagas/README.md#consistency).

Retries wait asynchronously **inside one delivery**. They hold a consumer slot and the original broker delivery. Include handling time and delays in Service Bus lock-renewal and query-timeout budgets. Backoff honours cancellation. A restart or broker redelivery starts a new budget. For example, three deliveries with two local retries each can invoke a handler nine times. Use broker delivery limits with `TransportDefault`. Local retry delays do not survive a process restart.

The policy covers handler dispatch. It does not retry malformed input, outgoing publishes, reply transmission or broker settlement. A failure to send a normal query reply can still cause broker redelivery. Duplicate detection records successful commands and events only after all handlers succeed. Monitor [log events](#log-events) 1010–1013 and [`route66.handler.retries`](#metrics).

## Standalone durable inbox

Install [`Late4dTrain.Route66.Inbox`](src/Late4dTrain.Route66.Inbox/README.md) on the receiving application to commit a delivery receipt and its business writes together. Add your SQL driver, or install [`Late4dTrain.Route66.Inbox.MongoDb`](src/Late4dTrain.Route66.Inbox.MongoDb/README.md) for a MongoDB replica set or transaction-capable cluster.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseInbox(inbox =>
    {
        inbox.For<PlaceOrder>();
        inbox.UseSqlServer(() => new Microsoft.Data.SqlClient.SqlConnection(ordersConnection));
        inbox.EnsureCreated = true;
    });
    // Register the handler and incoming route as usual.
});
```

For PostgreSQL select `inbox.UsePostgreSql(() => new Npgsql.NpgsqlConnection(ordersConnection))`. For MongoDB select `inbox.UseMongoDb(database)`. Inject `IInboxSession` and use both its connection and transaction for SQL writes, or pass `IMongoDbInboxSession.Session` to each MongoDB operation. Route66 owns the transaction.

Route66 resolves event subscribers in the handler scope before opening the inbox transaction. An empty list creates no receipt. A committed receipt skips handler callbacks on redelivery while allowing [recovery of pending saga sends](#messages-delivered-more-than-once). A failure or cancellation before commit rolls back enlisted writes and releases the receipt for retry.

Use the same `Source` on all replicas and a distinct one per receiving application. The inbox identifies broker deliveries by producer source and message ID, and Direct deliveries by message ID. Keep receipts beyond the longest expected redelivery window. Cleanup defaults to one batch of 1,000 receipts per minute per host after seven days of retention.

**Sends are immediate.** A rollback cannot undo a publish, HTTP call or write outside the transaction. Use the outbox when outgoing messages need to survive a failure. Both features can run in one application with disjoint `For<T>()` selections. Omitting filters selects all ordinary commands and events. Queries and saga-only deliveries do not reserve ordinary receipts.

When removing the last ordinary subscriber or a command decorator, keep the same `Source`, receipt store and contract selection for the redelivery window. The [saga-only lookup](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) checks for work committed by the previous deployment.

## Transactional outbox for ordinary handlers

Opt in on the **receiving** application when a business change and outgoing messages must commit together. Install [`Late4dTrain.Route66.Outbox`](src/Late4dTrain.Route66.Outbox/README.md) with your SQL driver, or [`Late4dTrain.Route66.Outbox.MongoDb`](src/Late4dTrain.Route66.Outbox.MongoDb/README.md) for MongoDB transactions.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UsePostgreSql(() => new Npgsql.NpgsqlConnection(ordersConnection));
        outbox.EnsureCreated = true;
    });
    // Register your existing incoming and outgoing routes here.
});
```

For SQL Server use `outbox.UseSqlServer(() => new Microsoft.Data.SqlClient.SqlConnection(ordersConnection))`. For a MongoDB replica set use `outbox.UseMongoDb(database)`. Choose one store. Use a stable, distinct `Source` for each application and the same value for its replicas.

**Enlist the business write.** Use the injected [`IOutboxSession` connection and transaction](src/Late4dTrain.Route66.Outbox/README.md#postgresql-example) or pass [`IMongoDbOutboxSession.Session`](src/Late4dTrain.Route66.Outbox.MongoDb/README.md#register-the-store) to MongoDB operations. Independent writes and external calls cannot be rolled back by Route66.

The handler awaits `SendAsync` and `PublishAsync` to buffer snapshots. A failed attempt rolls back its transaction. On commit, Route66 sends the batch in order and records progress after each message. A hosted worker retries undelivered messages with the original IDs. Delivery remains **at least once**. Use idempotent consumers. Queries and scheduling are immediate.

The [saga runner](src/Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) keeps saga sends independent of this transaction, including when a command or event decorator calls the saga adapter. An ordinary rollback can discard the decorator's buffered messages while the saga's saved messages remain available for delivery.

See [recovery, leases and duplicate detection](src/Late4dTrain.Route66.Outbox/README.md#recovery-and-duplicates) for retention, post-commit failures and manual dispatch.

## Queries over brokers

A query can go to another application over Azure Service Bus or RabbitMQ, and `QueryAsync` returns its answer as if the handler were handled directly. The asking application routes the query with `Query<T>().To(queue)`; the answering application receives it like any other message, with an ordinary `IQueryHandler`:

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

// In the bar: receive the RabbitMQ query
options.UseRabbitMq(rabbitMqConnectionString, rabbitMq => rabbitMq.Receive<GetDrinks>().From("bar-queries"));

// In the kitchen: receive the Service Bus query
options.UseAzureServiceBus(serviceBusConnectionString, serviceBus =>
    serviceBus.Receive<GetDishes>().WithHandler<GetDishesHandler>().From("kitchen-queries"));
```

```csharp
IReadOnlyList<Drink> drinks = await queryRouter.QueryAsync<GetDrinks, IReadOnlyList<Drink>>(new GetDrinks());
```

**Where answers come back:**
- **RabbitMQ:** through direct reply-to. The asking application consumes the pseudo-queue `amq.rabbitmq.reply-to` on the channel it sends its queries on, and the broker hands each answer straight back to that channel. There's no queue to create, and nothing is left behind when the application stops.
- **Service Bus:** to `AnswerQueue`, a queue with sessions. Each instance of the asking application receives a session of its own, so instances can share the queue and each gets its own answers. `EnsureCreated()` creates it with sessions; created any other way, it needs `RequiresSession`. A query route without an `AnswerQueue` fails at `AddRoute66`.

**Timeouts:** `QueryAsync` waits up to the transport's `QueryTimeout`, 30 seconds by default, then throws `QueryTimeoutException`, a `TimeoutException`. The query expires from its queue at the same time (RabbitMQ's `expiration`, Service Bus's time to live), so it isn't answered after nobody is waiting. Cancelling `QueryAsync`'s token stops waiting at once.

**Failures:**
- **The handler fails** — After any configured retries, a failure reply carries the exception’s type and message. `QueryAsync` throws `QueryFailedException` with `ErrorType`, `ErrorMessage` and `AnsweredBy`, the answering application’s [source](#setting-the-source). The stack trace stays in event 1006 on the answering side. The default behavior completes the request after sending the reply. A permanent failure also rejects the request.
- **The answering application can't read the query, or doesn't receive it on that queue:** `QueryFailedException` too, with `ErrorType` `route66.rejected`, and the query is dead-lettered or rejected like any message that can never be handled.
- **Nothing receives from the queue:** the query times out.
- **The queue doesn't exist:** sending fails at once. RabbitMQ throws `PublishException`, because queries are mandatory; Service Bus throws a `ServiceBusException`.

**The answer** is a CloudEvent too:
- `type`: the query's type, followed by `.answered`, or `.failed` for a failure;
- `causationid`: the query's ID, which is how the asking application matches the answer to the caller waiting for it;
- `correlationid`: the query's conversation, which the answering handler runs in, as any received message's handler does;
- the data: the result, serialized with the answering application's serializer, or nothing for a null result. A failure's data is a `QueryFailure`: `ErrorType` and `Message`.

**A null result comes back as null**, and `QueryAsync` returns it rather than throwing, even where `TResult` isn't nullable. The answering handler's `null` and an answer whose data is empty are the same thing on the wire, so declare the result nullable, `IQuery<DinnerDetails?>`, when the handler can return none.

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
- **Nesting:** a direct message handled inside another message's handler nests its scope inside that handler's scope. The innermost scope is the message being handled.

**What's never logged:** message contents.
- **What is logged:** message IDs, .NET type names, queue, topic and exchange names, and saga names and keys. Don't use personal data, such as an email address, as a saga key.
- **Rejected messages:** the reason Route66 logs for a rejected message can include the serializer's error message. The default serializer's messages don't contain the data.

**Exceptions:** each exception is logged once, where Route66 deals with it:
- in a receive loop, which hands the message back to the broker to be delivered again;
- where a received query's handler fails, and the failure is sent back to the application that asked;
- in the Direct scheduler, where nobody awaits the handler;
- in the saga resender.

An exception that reaches your own code, such as a handler's exception thrown from a direct `SendAsync`, is yours to log; Route66 doesn't log it as well.

**Without dependency injection:** `HandlerRunner`, the transports, receive loops, entity creators and the scheduler take a logger in their constructors. Most want the closed generic for their own category, such as `ILogger<HandlerRunner>`, which `ILoggerFactory.CreateLogger<T>()` returns; a plain `ILogger` won't compile for those.

### Log events

Every log has a stable event ID, so you can filter or alert on it. Each package has its own range: 1000–1999 for the core, 2000–2999 for Direct, 3000–3999 for Azure Service Bus, 4000–4999 for RabbitMQ and 5000–5999 for sagas. Categories are shown without the `Late4dTrain.Route66.` prefix.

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
| 1009 | `RejectionReplyCreationFailed` | Warning | `Receiving.ReceivedMessageProcessor` | Could not create a failure reply for a rejected message |
| 1010 | `HandlerRetryScheduled` | Warning | `Handling.HandlerRunner` | Handler failure, message ID, retry number, limit and delay |
| 1011 | `HandlerRetriesStopped` | Warning | `Handling.HandlerRunner` | Retry budget exhausted or predicate declined the failure, with the final action |
| 1012 | `RetryClassificationFailed` | Error | `Handling.HandlerRunner` | The retry predicate threw. The original failure is treated as permanent. |
| 1013 | `HandlerScopeDisposalFailed` | Error | `Handling.HandlerRunner` | Scope disposal also failed after a handler error. The handler error takes precedence. |
| 2001 | `MessageScheduled` | Debug | `Direct.DirectScheduler` | A direct message was scheduled |
| 2002 | `ScheduledMessageCancelled` | Debug | `Direct.DirectScheduler` | It was cancelled before its handlers started |
| 2003 | `ScheduledMessageFailed` | Error | `Direct.DirectScheduler` | A scheduled message's handler threw |
| 2004 | `ScheduledMessagesDropped` | Warning | `Direct.DirectScheduler` | Scheduled messages were still waiting at shutdown, and were dropped |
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
| 3013 | `MessageDeadLettered` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A message was dead-lettered, with the reason |
| 3014 | `ReceivingFailed` | Error | `AzureServiceBus.ServiceBus{ReceiveLoop,AnswerReceiver}` | The Service Bus processor reported an error |
| 3015 | `AnswerNotSent` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | A query was answered, but had no `ReplyTo` to send the answer to |
| 3016 | `ReceivingAnswersStarted` | Information | `AzureServiceBus.ServiceBusAnswerReceiver` | Receiving answers from the answer queue started, on the first query |
| 3017 | `UnreadableAnswer` | Warning | `AzureServiceBus.ServiceBusAnswerReceiver` | A message on the answer queue wasn't a CloudEvent, and was ignored |
| 3018 | `RejectionReplyFailed` | Warning | `AzureServiceBus.ServiceBusReceiveLoop` | Could not send the failure reply for a rejected message |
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
| 4013 | `MessageRejected` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A message was rejected without requeue, with the reason |
| 4014 | `AnswerNotSent` | Warning | `RabbitMq.RabbitMqReceiveLoop` | A query was answered, but had no `reply_to` to send the answer to |
| 4015 | `UnreadableAnswer` | Warning | `RabbitMq.RabbitMqQueryChannel` | A message that arrived as an answer wasn't a CloudEvent, and was ignored |
| 4016 | `RejectionReplyFailed` | Warning | `RabbitMq.RabbitMqReceiveLoop` | Could not publish the failure reply for a rejected message |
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
| 5007 | `SagaCancelled` | Debug | `Sagas.SagaRunner` | A saga was cancelled |
| 5008 | `SagaInstanceChanged` | Information | `Sagas.SagaRunner` | A retry was skipped because its original saga instance was gone or replaced |
| 5010 | `UnsentMessagesResent` | Information | `Sagas.SagaUnsentMessageResender` | The resender sent a saga's leftover messages |
| 5011 | `ResendingFailed` | Warning | `Sagas.SagaUnsentMessageResender` | Sending them failed; it tries again later |
| 5012 | `LookingForUnsentMessagesFailed` | Error | `DependencyInjection.SagaUnsentMessageResendService` | Searching the store for leftover messages failed |
| 6001 | `OutboxDuplicate` | Information | `Outbox.OutboxDispatcher` | A committed outbox receipt skipped ordinary handlers |
| 6002 | `OutboxDeliveryFailed` | Warning | `Outbox.OutboxDispatcher` | Dispatch failed and the committed batch remains pending |
| 6003 | `OutboxSweepFailed` | Error | `Outbox.OutboxDispatcher` | A recovery sweep failed |
| 6004 | `OutboxLeaseLost` | Warning | `Outbox.OutboxDispatcher` | A worker lost ownership or its saved position changed |
| 6005 | `OutboxTransactionCleanupFailed` | Error | `Outbox.OutboxDispatcher` | Disposing a handler transaction failed |
| 6006 | `OutboxDelivered` | Debug | `Outbox.OutboxDispatcher` | A batch was fully dispatched |
| 7001 | `InboxDuplicate` | Information | `Inbox.InboxMaintenance` | A committed inbox receipt skipped ordinary handlers |
| 7002 | `InboxCommitted` | Debug | `Inbox.InboxMaintenance` | The receipt and enlisted writes committed |
| 7003 | `InboxPurged` | Debug | `Inbox.InboxMaintenance` | Cleanup removed expired receipts |
| 7004 | `InboxPurgeFailed` | Error | `Inbox.InboxMaintenance` | Cleanup failed and will retry at the next interval |
| 7005 | `InboxTransactionCleanupFailed` | Error | `Inbox.InboxMaintenance` | Disposing the inbox transaction failed |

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
| `handle {message type}` | Internal | A message's handlers running, whether the message arrived through Direct or from a broker. The name uses the short type name, `handle MakeDinner`; the full name is on the `route66.message.type` attribute. |

**Across the broker:**
- **Carried in the message:** the send span's W3C trace context travels in the message as the CloudEvents `traceparent` and `tracestate` attributes; see [Message format](#message-format-cloudevents).
- **Continued by the receiver:** the receiver's process span continues that trace, so one trace shows a message from its send to its handlers, across applications.
- **Other senders:** this works for messages from other senders too, in any language, as long as they set those attributes.

**Parent or link:**
- **Default:** a process span that starts outside any other span is the child of the sender's span.
- **Inside another span:** a process span that starts inside another span (for example when the Service Bus or RabbitMQ client library's own tracing is on) becomes that span's child instead, with a link to the sender's span. That's what the conventions recommend.

**Handle spans** are children of the process span. For a direct message, they're children of the span the message was sent from. For a scheduled direct message, they're still children of the span it was scheduled from, even though they run later.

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
| `route66.handler.duration` | Histogram | `s` | `route66.message.type`, `route66.message.kind`, `error.type` | How long a message's handlers took, through Direct or received |
| `route66.handler.retries` | Counter | `{retry}` | `route66.message.type`, `error.type` | Local handler retries started after backoff. Excludes initial attempts, broker redeliveries and cancelled delays. |
| `route66.query.duration` | Histogram | `s` | `route66.message.type`, `messaging.system`, `messaging.destination.name`, `error.type` | How long a query sent over a broker took, from sending it to reading its answer; `error.type` is `QueryTimeoutException`'s or `QueryFailedException`'s full name when it failed |
| `route66.skipped_messages` | Counter | `{message}` | `route66.message.type`, `route66.skip_reason` (`already_handled` or `inbox_duplicate`) | [Duplicates](#messages-delivered-more-than-once) detected by the broker cache or inbox. Recovery can still retry pending saga sends. |
| `route66.saga.conflicts` | Counter | `{conflict}` | `route66.saga.name` | Saga steps run again because another message changed the saga first |
| `route66.saga.skipped_messages` | Counter | `{message}` | `route66.saga.name`, `route66.saga.skip_reason` (`already_handled`, `not_running` or `instance_changed`) | Messages a saga skipped |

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

**Reading a CloudEvent from another producer** is deliberately forgiving, since Route66 isn't always the sender:

| Attribute | Missing | Wrong |
|---|---|---|
| `type` | Rejected: there's no way to tell what it is | — |
| `id` | The broker's own message ID is used; rejected only if that's missing too | — |
| `specversion` | Accepted | Anything but `1.0` is rejected |
| `correlationid` | The message's own ID, so it starts its own conversation | — |
| `time` | The time it was received | Unparseable values are treated as missing |
| `datacontenttype` | Accepted | A different media type is rejected |

Both prefixes the AMQP binding allows are read, `cloudEvents_` and `cloudEvents:`, though Route66 sends the first.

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

- The class name loses its namespace, so `Orders.Created` and `Invoices.Created` would both be `com.late4dtrain.created`. Two message types sent through brokers can't share a name. Route66 checks this when the router is built, and asks you to name one of them with `[MessageType]`. Direct messages are never named, so they can't clash.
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

Without it, the entry assembly's name is used as a relative URI, URL-escaped; where there's no entry assembly, such as under a test runner, the app domain's friendly name is used instead. CloudEvents recommends an absolute URI, so set it for anything beyond local development.

Set it explicitly if you use [`RememberHandledMessages`](#messages-delivered-more-than-once): its cache keys contain the source, so a source that changes between hosts — `dotnet run` and `dotnet test` differ — quietly empties the window of remembered messages.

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
- **The context outlives the handler.** It holds the message's IDs and the router, both of which stay valid after `HandleAsync` returns and after the message's DI scope is disposed. So a handler can hand its context to a background task, and messages sent from there still continue the conversation. Anything else it resolved from the scope is disposed, so capture the context, not the scoped services. The two `CancelScheduled…` methods are the exception: they don't open the conversation, having nothing to send.
- **Entry points:** to join a conversation that started outside the application, for example one named by an incoming HTTP header, begin it explicitly:
  ```csharp
  using (MessageScope.BeginConversation(correlationIdFromRequest))
  {
      await commandRouter.SendAsync(new MakeDinner(dinnerId));
  }
  ```
- **Scheduled messages** join the conversation they were scheduled from, not the one current when they're delivered.
- **Direct IDs:** direct messages get IDs too. They never leave the process, so outside it they appear only as the cause of the broker messages they lead to.

### Serialization

Broker transports use [`SystemTextJsonMessageSerializer`](src/Late4dTrain.Route66.Serialization.SystemTextJson/README.md) by default. Its System.Text.Json options are independent of ASP.NET Core configuration.

| | What goes on the wire |
|---|---|
| Property names | The .NET names, unchanged: `{"DinnerId":"…","Dish":"Risotto"}`, not `dinnerId` |
| Reading them back | Case-sensitive. A `dish` property doesn't fill `Dish`; the property keeps its default, and nothing is thrown. |
| Enums | Numbers, so `Spice.Hot` is `1`. Renumbering an enum changes the meaning of messages already in a queue. |
| `null` | Written |

Contract attributes such as `[JsonPropertyName]` apply. To supply custom `JsonSerializerOptions`, implement `IMessageSerializer`.

**Serialize the message's own type, not an interface.** The serializer works from the static type it's called with, which is the type you pass to `SendAsync`, `PublishAsync` or `QueryAsync`:

```csharp
await router.SendAsync(new MakeDinner(id, "Risotto"));   // {"DinnerId":"…","Dish":"Risotto"}

ICommand command = new MakeDinner(id, "Risotto");
await router.SendAsync(command);                          // {} — and typed "…Abstractions.Messages.ICommand"
```

The second sends an empty body under the interface's name, and no route matches it either. Dispatching from a `List<ICommand>`, or from a variable the compiler widened, does this silently. Keep the concrete type, or call through a generic method that preserves it.

**Custom serializers** return text. Route66 encodes it as UTF-8 and sends `IMessageSerializer.ContentType` as `datacontenttype`. A receiver rejects a different media type. An absent content type is accepted and parameters are ignored, so `application/json; charset=utf-8` matches `application/json`.

Set `Serializer` inside each transport's callback; it applies to that `UseAzureServiceBus` or `UseRabbitMq` call's routes. Direct messages are never serialized, so no serializer is involved.

---

## Routing constraints and error behaviour

| Scenario | Result |
|---|---|
| Command or query with no registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Command or query with more than one registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Event with no registered handlers | Route is created; `PublishAsync` completes silently |
| Event with multiple registered handlers | Each is invoked in turn, until one throws |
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
No command handler registered for command type <FullName>
No query handler registered for query type <FullName>
Multiple command handlers registered for command type <FullName>. Exactly one handler is required.
Multiple query handlers registered for query type <FullName>. Exactly one handler is required.
Message types <FullName> and <FullName> are both named "<type name>". Give one of them its own name with [MessageType].
Multiple routes registered for command type <FullName>. Exactly one route is required.
```

These throw `InvalidOperationException`. A few arguments are checked separately, and throw `ArgumentException` or `ArgumentOutOfRangeException` where they're passed:

| Argument | Rejected when |
|---|---|
| `RememberHandledMessages(window)` | `window` isn't positive |
| `ScheduleSendAsync`/`SchedulePublishAsync(message, delay)` | `delay` is negative. The `DateTimeOffset` overload has no such check: a time in the past delivers at once. |
| `CancelScheduledSendAsync`/`CancelScheduledPublishAsync(id)` | `id` is null |
| `MessageScope.BeginConversation(correlationId)` | `correlationId` is empty or whitespace |
| `[MessageType("")]` | the name is empty |

## Testing your handlers

The assertions below use [Shouldly](https://shouldly.org/). Add `using Shouldly;` to your test file.

A handler is an ordinary class that takes a context, so there's nothing to mock away and no test host to start. There are three ways in, depending on how much of Route66 you want in the test.

**One handler, on its own.** Build the context yourself. `MessageMetadata` gives the handler its IDs, and the router you pass records what the handler sends:

```csharp
var sent = new List<ICommand>();
var context = new MessageContext<OrderDinner>(
    new OrderDinner(dinnerId, "Risotto"),
    new MessageMetadata("message-1", "conversation-1", causationId: null),
    new RecordingRouter(sent));

await new OrderDinnerHandler().HandleAsync(context);

sent.ShouldHaveSingleItem().ShouldBeOfType<CookDinner>();
```

`RecordingRouter` is yours: implement `IRoute66Router` and record the calls you assert on, throwing `NotSupportedException` from the rest. For a query handler, build a `QueryContext<TQuery>` the same way; it only needs an `IQueryRouter`.

**A chain of handlers, through the container.** Register the handlers, route them through Direct, and dispatch. Each message reaches its handler exactly as it would in production, including the conversation:

```csharp
var services = new ServiceCollection();
services.AddSingleton<Board>();
services.AddTransient<ICommandHandler<OrderDinner>, OrderDinnerHandler>();
services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();
services.AddRoute66(route66 => route66.UseDirect(direct =>
{
    direct.Send<OrderDinner>();
    direct.Send<CookDinner>();
}));

await using var provider = services.BuildServiceProvider();

using (MessageScope.BeginConversation("table-12"))
{
    await provider.GetRequiredService<ICommandRouter>().SendAsync(new OrderDinner(dinnerId, "Risotto"));
}
```

`OrderDinnerHandler` sends `CookDinner` through its context, so the second handler runs inside the first, and both see `CorrelationId` `table-12`. This is also how to test that your `AddRoute66` wiring is right: a missing handler or a message type routed twice throws here, at registration, exactly as it would at startup.

**A message type a broker would carry** can be routed through Direct in the test instead, so one test covers the handler without a broker. The handler can't tell the difference: the same `HandlerRunner` runs it either way. What that doesn't cover is the broker itself — serialization, settlement, redelivery — so keep a few tests against a real broker for those; see [Running the tests](#running-the-tests).

**A saga** needs a store. The in-memory one is enough, and `ISagaStateStore` reads the state back:

```csharp
services.AddRoute66(route66 =>
{
    route66.UseDirect(direct => direct.Publish<DinnerOrdered>());
    route66.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<DinnerSaga, DinnerState>().Named("dinner").StartsWith<DinnerOrdered>(message => message.DinnerId);
    });
});

await using var provider = services.BuildServiceProvider();
await provider.GetRequiredService<IEventRouter>().PublishAsync(new DinnerOrdered(dinnerId, "Ramen"));

var stored = await provider.GetRequiredService<ISagaStateStore>().FindAsync("dinner", dinnerId.ToString());
var state = JsonSerializer.Deserialize<DinnerState>(stored!.State!);
state.ShouldNotBeNull().Dish.ShouldBe("Ramen");
```

For a terminal step, assert that the record disappears after the last message is delivered. If sending fails, the store retains the unsent messages with a null `State`. Test both [explicit completion and cancellation](src/Late4dTrain.Route66.Sagas/README.md#finish-or-cancel-from-a-handler) and [automatic terminal mappings](src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#automatic-completion-and-cancellation).

**Time** comes from the `TimeProvider` in the container, both for a delay's due time and for the Direct scheduler's wait. Register `Microsoft.Extensions.TimeProvider.Testing`'s `FakeTimeProvider` as `TimeProvider` and a test can `Advance` past a scheduled message's delay instead of waiting for it. That's how this repository's own scheduling tests run.

---

## Running the tests

From the repository root, use the .NET 10 SDK. The solution includes the libraries, all seven test projects and the demos.

```sh
dotnet build src/Route66.slnx
dotnet test src/Route66.slnx --no-build
dotnet format src/Route66.slnx --verify-no-changes --no-restore
```

The [component test workflow](.github/workflows/component-tests.yml) runs on pull requests and pushes to `main`. You can also start it manually from Actions. It runs all seven test projects without external databases, brokers or Azure credentials. To run the same tests locally, even when you have integration settings configured, use

```sh
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
```

Mark tests that require an external service with `[Trait("Category", "Integration")]` on the test class or method. The full integration workflow runs both categories. Keep in-memory cases in the component suite.

For a focused run, each test project has its own guide.

| Project | What it checks |
|---|---|
| [Core](src/Late4dTrain.Route66.Core.Tests/README.md) | Routing, CloudEvents, query answers, diagnostics and configuration |
| [Direct](src/Late4dTrain.Route66.Direct.Tests/README.md) | Handler scopes, registration, scheduling and cancellation |
| [Service Bus](src/Late4dTrain.Route66.AzureServiceBus.Tests/README.md) | Queues, subscriptions, queries, settlement and mixed routing |
| [RabbitMQ](src/Late4dTrain.Route66.RabbitMq.Tests/README.md) | Publishing, bindings, acknowledgements, delayed delivery and replies |
| [Sagas](src/Late4dTrain.Route66.Sagas.Tests/README.md) | Lifecycle, conflicts, duplicate handling, resending and store contracts |
| [Inbox](src/Late4dTrain.Route66.Inbox.Tests/README.md) | Concurrent deliveries, enlisted writes, cancellation, restart, retention and cache interaction |
| [Outbox](src/Late4dTrain.Route66.Outbox.Tests/README.md) | Transaction rollback, duplicate receipts, leased dispatch and recovery after restart |

Leave the variables below unset for local unit tests. For integration tests supply them through the environment of the test process and rerun the same command. Use isolated test resources. Fixtures create entities and write data, and some store tests leave schema objects behind.

| Variable | Tests |
|---|---|
| `ROUTE66_RABBITMQ_CONNECTION_STRING` | RabbitMQ broker tests (RabbitMQ 4.4 or later) |
| `ROUTE66_SERVICEBUS_CONNECTION_STRING` | Service Bus namespace tests (Standard tier, with the Manage claim) |
| `ROUTE66_SQLSERVER_CONNECTION_STRING`, `ROUTE66_POSTGRESQL_CONNECTION_STRING`, `ROUTE66_MONGODB_CONNECTION_STRING`, `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | The saga stores' tests |
| `ROUTE66_SQLSERVER_CONNECTION_STRING`, `ROUTE66_POSTGRESQL_CONNECTION_STRING` | Inbox and outbox tests against the matching relational store |
| `ROUTE66_INBOX_MONGODB_CONNECTION_STRING` | MongoDB inbox integration tests on a replica set or transaction-capable cluster |
| `ROUTE66_OUTBOX_MONGODB_CONNECTION_STRING` | MongoDB outbox integration tests on a replica set or transaction-capable cluster |

A single-node MongoDB replica set in Docker supports the inbox and outbox transactions. Start MongoDB with `--replSet`, initialize the replica set and wait for the node to become primary. Set each MongoDB variable for the suites you want to run. All three can use the same isolated replica set. An unset variable skips that suite's MongoDB tests.

The [integration workflow](.github/workflows/integration-tests.yml) runs `src/Route66.slnx` in Release mode. Start it manually from Actions or through the release workflow.

- RabbitMQ, PostgreSQL, MongoDB and optionally SQL Server run in containers.
- With Azure enabled, [Terraform](deploy/azure/terraform/README.md) uses remote state for the run. The workflow verifies that the Service Bus and Azure Tables tests ran, then a separate job handles cleanup.
- With Azure disabled, the workflow uses Azurite for Azure Tables and skips the Service Bus namespace tests.

## Releasing

Each component is released on its own, with its own [semantic version](https://semver.org), by pushing a tag `<component>/v<version>` on `main`:

```sh
git tag rabbitmq/v1.4.0
git push origin rabbitmq/v1.4.0
```

| Component | Packages | Depends on |
|---|---|---|
| `core` | `Late4dTrain.Route66.Core`, `.Serialization.SystemTextJson`, `.Extensions.Microsoft.DependencyInjection` | |
| `direct` | `Late4dTrain.Route66.Direct`, `.Direct.Extensions.Microsoft.DependencyInjection` | `core` |
| `servicebus` | `Late4dTrain.Route66.AzureServiceBus`, `.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `core` |
| `rabbitmq` | `Late4dTrain.Route66.RabbitMq`, `.RabbitMq.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas` | `Late4dTrain.Route66.Sagas`, `.Sagas.Extensions.Microsoft.DependencyInjection` | `core` |
| `sagas-sqlserver`, `sagas-postgresql`, `sagas-mongodb`, `sagas-azuretables` | `Late4dTrain.Route66.Sagas.SqlServer`, `.PostgreSql`, `.MongoDb`, `.AzureTableStorage` | `sagas`, `core` |
| `inbox` | `Late4dTrain.Route66.Inbox` | `core` |
| `inbox-mongodb` | `Late4dTrain.Route66.Inbox.MongoDb` | `inbox`, `core` |
| `outbox` | `Late4dTrain.Route66.Outbox` | `core` |
| `outbox-mongodb` | `Late4dTrain.Route66.Outbox.MongoDb` | `outbox`, `core` |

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
3. **Azure integration tests** require the identity settings and remote state configuration described in [GitHub Actions setup](deploy/azure/terraform/README.md#github-actions-setup).
4. **SQL Server tests (optional):** set the repository variable `ROUTE66_RELEASE_SQL_SERVER` to `true` to run them before each release. Running them means accepting [the SQL Server container's licence terms](https://go.microsoft.com/fwlink/?linkid=857698).

**Licence:** the repository has no licence yet, so the packages would be published without one, and nobody could legally use them. The package check warns about this on every release. Choose a licence, then either:
- set `<PackageLicenseExpression>`, such as `MIT`, in `src/Directory.Build.props`; or
- add a `LICENSE` file and point `<PackageLicenseFile>` at it.

## Project structure

The [solution](src/Route66.slnx) groups projects by component. The [package index](#packages) links to each library’s guide. The [test project index](#running-the-tests) and [demo index](demo/README.md) cover the test and application projects.

Selected entry points under `src/`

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
    HandlerRunner.cs            Runs each dispatch attempt in a fresh DI scope
  Recoverability/
    RecoverabilityOptions.cs    Retry limits, delay settings, exception predicate and exhaustion action
    RecoverabilityPolicy.cs     Validated policy snapshot and capped exponential backoff with jitter
    HandlerRecovery.cs          Failure classification, cancellation-aware waits and retry metrics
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

Late4dTrain.Route66.Direct/
  Direct{Command,Query,Event}Transport.cs   Resolve handlers from a new DI scope per dispatch and hand them a context, inside the message's scope
  DirectScheduler.cs                        Holds scheduled messages in memory and dispatches them when they're due

Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/
  Route66ServiceCollectionExtensions.cs   AddRoute66, in code or from configuration; registers the router once
  Route66Builder.cs                       Extended by each transport's Use… method; Add*Route; Source; MessageTypePrefix;
                                          WhenConfigured and GetMessageType for configured routes
  Route66ConfigurationExtensions.cs       Reading a package's section: unknown and missing settings fail with their path
  Route66RouteRegistry.cs                 Internal; collects routes, the source and the prefix, and builds the router
  Route66ServiceProviderExtensions.cs     GetEnvelopeFactoryFor, which broker transports use to name their message types up front

Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/
  DirectRoute66BuilderExtensions.cs    UseDirect
  Route66DirectOptions.cs             Receive, Send, Publish, Query, ScheduleSend and SchedulePublish

Late4dTrain.Route66.AzureServiceBus/
  ServiceBusEntityCreator.cs          Provision queues, topics and subscriptions
  ServiceBusReceiveLoop.cs            Receive and settle deliveries
  ServiceBusAnswerReceiver.cs         Listen for query replies

Late4dTrain.Route66.RabbitMq/
  RabbitMqEntityCreator.cs            Provision queues, exchanges and bindings
  RabbitMqReceiveLoop.cs              Consume and settle deliveries

Late4dTrain.Route66.{AzureServiceBus,RabbitMq}.Extensions.Microsoft.DependencyInjection/
  Transport registration, configuration, connection caches and hosted services

Late4dTrain.Route66.Core.Tests/
  MessageContextTests.cs
  MessageScopeTests.cs
  MessageEnvelopeFactoryTests.cs
  MessageTypeNamesTests.cs
  PendingQueriesTests.cs
  QueryAnsweringTests.cs
  Route66EnvelopeSettingsTests.cs
  Fixtures/

Late4dTrain.Route66.Direct.Tests/
  DirectCommandRegistrationTests.cs
  DirectEventRegistrationTests.cs
  DirectMessageContextTests.cs
  DirectQueryRegistrationTests.cs
  DirectSchedulingTests.cs
  Fixtures/
    DirectCommandRegistrationFixture.cs
    DirectEventRegistrationFixture.cs
    DirectMessageContextFixture.cs
    DirectQueryRegistrationFixture.cs
    DirectSchedulingFixture.cs

Late4dTrain.Route66.Inbox/
  HandlerInbox.cs                 Receipt reservation and scoped session
  InboxMaintenance.cs             Provisioning and hosted cleanup
  Relational/                     SQL Server and PostgreSQL
Late4dTrain.Route66.Inbox.MongoDb/
  MongoDbInboxStore.cs            Optional MongoDB inbox transactions

Late4dTrain.Route66.Outbox/
  HandlerOutbox.cs                Transaction boundary and receipt handling
  OutboxDispatcher.cs             Leases, ordered delivery and progress
  OutboxWorker.cs                 Hosted recovery and receipt cleanup
  Relational/                     SQL Server and PostgreSQL
Late4dTrain.Route66.Outbox.MongoDb/
  MongoDbOutboxStore.cs           Optional MongoDB transactions and session support

Late4dTrain.Route66.Sagas/
  ISagaHandler.cs and lifecycle interfaces   A saga's steps and their roles
  ISagaContext.cs                    The message context and conditional outcomes
  ISagaStateStore.cs                 The store contract: conditional inserts, updates and deletes
  InMemorySagaStateStore.cs          The store for tests and local development
  SagaRunner.cs                      Finds, runs and saves a step, retrying on conflicts and sending held messages after saving
  SagaMessageHandlers.cs             A saga's part in dispatch, as an ordinary command or event handler

Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/
  SagaRoute66BuilderExtensions.cs    UseSagas
  Route66SagaOptions.cs              The store, and Add<TSaga, TState>
  SagaRegistration.cs                StartsWith, ContinuesWith, EndsWith, CancelsWith, Named

Late4dTrain.Route66.Sagas.{SqlServer,PostgreSql,MongoDb,AzureTableStorage}/
  *SagaStateStore.cs                 The store, with its table script or table creation
  *SagaStoreOptions.cs               Connection string and table or collection names
  *SagaStoreExtensions.cs            Use…Store on Route66SagaOptions

```

Outside `src`:

```
build/release.py                          Plans and checks a release from its tag; see Releasing
.github/workflows/integration-tests.yml   Every test against real services, by hand or before a release
.github/workflows/release.yml             Releases a component's packages to nuget.org from a <component>/v<version> tag
deploy/azure/terraform/                   The Azure resources the integration tests use
demo/                                     Runnable demos, one for each transport and one mixing them; see demo/README.md
```
