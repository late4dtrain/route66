# Route66 — InProcess Transport

Route66 is a message routing library for .NET that decouples message senders from their handlers via a transport abstraction. This document covers the **InProcess transport**, which dispatches commands, queries, and events entirely within the same process using the .NET dependency injection container.

## Packages

| Package | Description |
|---|---|
| `Late4dTrain.Route66.Core` | Core abstractions (message, handler, router and transport interfaces) and the `Route66Router` that every transport adds routes to |
| `Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection` | `AddRoute66` and the `Route66Builder` that each transport's `Use…` method extends |
| `Late4dTrain.Route66.InProcess` | InProcess transport implementation |
| `Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection` | `UseInProcess` for wiring up InProcess routes |
| `Late4dTrain.Route66.Serialization.SystemTextJson` | `SystemTextJsonMessageSerializer`, the default serializer for broker transports |
| `Late4dTrain.Route66.RabbitMq` | RabbitMQ transport implementation |
| `Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` | `UseRabbitMq` for wiring up RabbitMQ routes |

---

## Message types

All messages implement `IMessage`, which carries a `CorrelationId` for tracing. Broker transports also copy it to the broker's own correlation ID; on Azure Service Bus that is `ServiceBusMessage.CorrelationId`.

| Interface | Purpose |
|---|---|
| `ICommand` | A fire-and-forget instruction that mutates state |
| `IEvent` | A notification that something has happened (fan-out to zero or more handlers) |
| `IQuery<TResult>` | A read request that returns a typed result |

```csharp
public sealed record CreateDinner(Guid DinnerId) : ICommand
{
    public Guid CorrelationId { get; set; } = Guid.NewGuid();
}

public sealed record DinnerCreated(Guid DinnerId) : IEvent
{
    public Guid CorrelationId { get; set; } = Guid.NewGuid();
}

public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerDetails>
{
    public Guid CorrelationId { get; set; } = Guid.NewGuid();
}
```

---

## Handlers

| Interface | Constraint |
|---|---|
| `ICommandHandler<TCommand>` | Exactly **one** per command type |
| `IQueryHandler<TQuery, TResult>` | Exactly **one** per query type |
| `IEventHandler<TEvent>` | Zero or more per event type |

Commands don't return a result, which keeps their handlers the same whether a command is handled in-process or sent over a broker.

```csharp
public class CreateDinnerHandler : ICommandHandler<CreateDinner>
{
    public Task HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
    {
        // mutate state
        return Task.CompletedTask;
    }
}

public class GetDinnerHandler : IQueryHandler<GetDinner, DinnerDetails>
{
    public Task<DinnerDetails> HandleAsync(GetDinner query, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DinnerDetails(query.DinnerId, "in-process"));
    }
}

public class DinnerCreatedAuditHandler : IEventHandler<DinnerCreated>
{
    public Task HandleAsync(DinnerCreated @event, CancellationToken cancellationToken = default)
    {
        // audit log
        return Task.CompletedTask;
    }
}
```

---

## Registration

### 1. Add handlers to the DI container

Register command and query handlers before calling `AddRoute66`, which checks that each has exactly one. Event handlers are resolved when the event is published, so they can be registered at any point.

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

`IRouter` combines all three interfaces and can be injected when a single dependency is preferred.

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

Every transport adds its routes to one shared `Route66Router`, so transports can be mixed freely. `ICommandRouter`, `IEventRouter`, `IQueryRouter` and `IRouter` all resolve to that router, which dispatches each message type to the transport it was routed to:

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

Azure Service Bus serializes messages with System.Text.Json by default; set `serviceBus.Serializer` to use any other `IMessageSerializer`. The message type is sent in the `Route66MessageType` application property (`MessageTypeHeader` in Core).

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
- Publisher confirms are on, so `SendAsync`/`PublishAsync` complete only once the broker has accepted the message. Messages are persistent and carry the correlation ID in `correlation_id` and the message type in the `Route66MessageType` header.
- The connection opens on the first send, one per connection string, and is closed when the container is disposed. Each publish uses its own channel.
- Route66 does not declare queues, exchanges or bindings; create them as part of your infrastructure.
- Set `rabbitMq.Serializer` to replace the default System.Text.Json serializer.

The broker tests in `Late4dTrain.Route66.RabbitMq.Tests` are skipped unless `ROUTE66_RABBITMQ_CONNECTION_STRING` points at a broker, for example:

```sh
docker run -d --name route66-rabbitmq -p 5672:5672 -e RABBITMQ_DEFAULT_USER=route66 -e RABBITMQ_DEFAULT_PASS=route66 rabbitmq:4-alpine
ROUTE66_RABBITMQ_CONNECTION_STRING=amqp://route66:route66@localhost:5672/ dotnet test src/Route66.sln
```

---

## Routing constraints and error behaviour

| Scenario | Result |
|---|---|
| Command or query with no registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Command or query with more than one registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Event with no registered handlers | Route is created; `PublishAsync` completes silently |
| Event with multiple registered handlers | All handlers are invoked sequentially |
| Dispatching a message type with no registered **route** | `InvalidOperationException` thrown at dispatch time |
| Same message type routed by more than one transport | `InvalidOperationException` thrown at `AddRoute66` time |

Error messages follow the pattern:

```
No route found for command type <FullName>
No route found for query type <FullName>
No route found for event type <FullName>
Multiple command handlers registered for command type <FullName>. Exactly one handler is required.
Multiple query handlers registered for query type <FullName>. Exactly one handler is required.
Multiple routes registered for command type <FullName>. Exactly one route is required.
```

---

## Project structure

```
Late4dTrain.Route66.Core/
  Abstractions/
    Messages/     IMessage, ICommand, IEvent, IQuery<TResult>
    Handlers/     ICommandHandler<>, IEventHandler<>, IQueryHandler<,>
    Routers/      ICommandRouter, IEventRouter, IQueryRouter, IRouter
    Serializer/   IMessageSerializer, IMessageDeserializer
    Transport/    ICommandTransport, IEventTransport, IQueryTransport
  Messaging/
    MessageTypeHeader.cs      Header name and value format that broker transports use for the message type
  Routing/
    Route66Router.cs          The single router; dispatches each message type to its transport

Late4dTrain.Route66.Serialization.SystemTextJson/
  SystemTextJsonMessageSerializer.cs   Default IMessageSerializer for broker transports

Late4dTrain.Route66.InProcess/
  InProcess{Command,Query,Event}Transport.cs   Resolve handlers from a new DI scope per dispatch

Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/
  Route66ServiceCollectionExtensions.cs   AddRoute66; registers the router once
  Route66Builder.cs                       Extended by each transport's Use… method; Add*Route
  Route66RouteRegistry.cs                 Internal; collects routes and builds the router

Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection/
  InProcessRoute66BuilderExtensions.cs    UseInProcess
  Route66InProcessOptions.cs              RegisterHandlersFor, RegisterHandlersFromAssembly

Late4dTrain.Route66.InProcess.Tests/
  InProcessAssemblyScanTests.cs
  InProcessCommandRegistrationTests.cs
  InProcessEventRegistrationTests.cs
  InProcessQueryRegistrationTests.cs
  Fixtures/
    InProcessAssemblyScanFixture.cs
    InProcessCommandRegistrationFixture.cs
    InProcessEventRegistrationFixture.cs
    InProcessQueryRegistrationFixture.cs

Late4dTrain.Route66.InProcess.Tests.Scanning/
  ScanTargets.cs              Messages and handlers in their own assembly for the assembly-scan tests
```
