# Route66 — InProcess Transport

Route66 is a message routing library for .NET that decouples message senders from their handlers via a transport abstraction. This document covers the **InProcess transport**, which dispatches commands, queries, and events entirely within the same process using the .NET dependency injection container.

## Packages

| Package | Description |
|---|---|
| `Late4dTrain.Route66.Core` | Core abstractions: message interfaces, handler interfaces, router interfaces |
| `Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection` | `AddRoute66` and the `Route66Builder` that each transport's `Use…` method extends |
| `Late4dTrain.Route66.InProcess` | InProcess transport and router implementation |
| `Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection` | `UseInProcess` for wiring up InProcess routes |

---

## Message types

All messages carry a `CorrelationId` for tracing.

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
| `ICommandHandler<TCommand, TResult>` | Exactly **one** per command type |
| `IQueryHandler<TQuery, TResult>` | Exactly **one** per query type |
| `IEventHandler<TEvent>` | Zero or more per event type |

```csharp
public class CreateDinnerHandler : ICommandHandler<CreateDinner, bool>
{
    public Task<bool> HandleAsync(CreateDinner command, CancellationToken cancellationToken = default)
    {
        // mutate state
        return Task.FromResult(true);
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

Register your handlers before calling `AddRoute66`. Events support multiple handlers; commands and queries require exactly one.

```csharp
// Commands — exactly one handler required
services.AddTransient<ICommandHandler<CreateDinner, bool>, CreateDinnerHandler>();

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

To register every message type found in an assembly automatically:

```csharp
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess =>
    {
        inProcess.RegisterHandlersFromAssembly(typeof(CreateDinner).Assembly);
    });
});
```

`RegisterHandlersFromAssembly` scans for all concrete types that implement `ICommand`, `IEvent`, or `IQuery<TResult>` and registers a route for each.

---

## Routing constraints and error behaviour

| Scenario | Result |
|---|---|
| Command or query with no registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Command or query with more than one registered handler | `InvalidOperationException` thrown at `AddRoute66` time |
| Event with no registered handlers | Route is created; `PublishAsync` completes silently |
| Event with multiple registered handlers | All handlers are invoked sequentially |
| Dispatching a message type with no registered **route** | `InvalidOperationException` thrown at dispatch time |

Error messages follow the pattern:

```
No route found for command type <FullName>
No route found for query type <FullName>
No route found for event type <FullName>
Multiple command handlers registered for command type <FullName>. Exactly one handler is required.
Multiple query handlers registered for query type <FullName>. Exactly one handler is required.
```

---

## Project structure

```
Late4dTrain.Route66.Core/
  Abstractions/
    Messages/     ICommand, IEvent, IQuery<TResult>
    Handlers/     ICommandHandler<,>, IEventHandler<>, IQueryHandler<,>
    Routers/      ICommandRouter, IEventRouter, IQueryRouter, IRouter
    Factories/    ICommandTransportFactory, IEventTransportFactory, IQueryTransportFactory
    Transport/    ICommandTransport, IEventTransport, IQueryTransport

Late4dTrain.Route66.InProcess/
  InProcessTransporter.cs     InProcessRouter + transport and factory implementations

Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/
  Route66ServiceCollectionExtensions.cs   AddRoute66
  Route66Builder.cs                       Extended by each transport's Use… method

Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection/
  InProcessRoute66BuilderExtensions.cs    UseInProcess
  Route66InProcessOptions.cs              RegisterHandlersFor, RegisterHandlersFromAssembly
  InProcess{Command,Query,Event}Route.cs  Internal route descriptions

Late4dTrain.Route66.InProcess.Tests/
  InProcessCommandRegistrationTests.cs
  InProcessEventRegistrationTests.cs
  InProcessQueryRegistrationTests.cs
  Fixtures/
    InProcessCommandRegistrationFixture.cs
    InProcessEventRegistrationFixture.cs
    InProcessQueryRegistrationFixture.cs
```
