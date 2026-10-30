# Route66 InProcess transport

Dispatches commands, queries and events to handlers in the same process, through the .NET dependency injection container. Messages aren't serialized and never leave the process. It's the only Route66 transport that handles queries.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.InProcess` | `InProcessCommandTransport`, `InProcessQueryTransport`, `InProcessEventTransport` |
| `Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection` | `UseInProcess` and `Route66InProcessOptions` |

Messages, handlers and routers are described in the [main README](../../README.md).

## Quick start

```csharp
// 1. Register the handlers. Command and query handlers must be registered before AddRoute66.
services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>();
services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();
services.AddTransient<IEventHandler<DinnerCreated>, DinnerCreatedAuditHandler>();

// 2. Route the messages in-process.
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

```csharp
// 3. Inject ICommandRouter, IQueryRouter, IEventRouter, or IRouter for all three.
await commandRouter.SendAsync(new CreateDinner(dinnerId), cancellationToken);
DinnerDetails details = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(new GetDinner(dinnerId), cancellationToken);
await eventRouter.PublishAsync(new DinnerCreated(dinnerId), cancellationToken);
```

## Options

`UseInProcess(Action<Route66InProcessOptions> configure)` runs `configure` once, then adds an in-process route for every message type it registered.

| `Route66InProcessOptions` member | What it does |
|---|---|
| `RegisterHandlersFor<TMessage>()` | Routes one message type in-process |
| `RegisterHandlersFromAssembly(Assembly assembly)` | Routes every message type that a handler class in `assembly` handles |

The two can be combined. Within one `UseInProcess` call, registering a message type again is ignored.

### `RegisterHandlersFor<TMessage>()`

What it checks depends on the kind of message:

| `TMessage` is | Handlers required | When they must be registered |
|---|---|---|
| `ICommand` | Exactly one `ICommandHandler<TMessage>` | Before `AddRoute66`; checked immediately |
| `IQuery<TResult>` | Exactly one `IQueryHandler<TMessage, TResult>` | Before `AddRoute66`; checked immediately |
| `IEvent` | Any number, including none | Any time before the event is published; they're resolved per publish |

- The check counts registrations of the handler interface. `services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>()` counts; `services.AddTransient<CreateDinnerHandler>()` doesn't.
- Any lifetime works: transient, scoped or singleton.
- A type that isn't a command, query or event adds no route.

### `RegisterHandlersFromAssembly(Assembly assembly)`

```csharp
options.UseInProcess(inProcess =>
{
    inProcess.RegisterHandlersFromAssembly(typeof(CreateDinnerHandler).Assembly);
});
```

- Finds every concrete, non-generic class in `assembly` that implements `ICommandHandler<>`, `IQueryHandler<,>` or `IEventHandler<>`. It then calls `RegisterHandlersFor` for each message type those classes handle, so the same checks apply.
- It only adds routes. The handlers must still be registered in the container, by hand or with a scanning library. A handler class that's in the assembly but not in the container fails the check for commands and queries.
- Message types with no handler class in the assembly aren't routed. That leaves them free for a broker transport, for example commands that another service handles.

## How dispatch works

- **Scope:** each `SendAsync`, `QueryAsync` and `PublishAsync` creates a new DI scope and resolves the handlers from it. Scoped dependencies such as a `DbContext` get one instance per dispatch, disposed when the dispatch ends.
- **Completion:** the call completes when the handler does, and the cancellation token is passed to the handler.
- **Exceptions:** an exception from a handler reaches the caller unchanged.
- **Events:** event handlers run one after another, in the order they were registered. If one throws, the remaining handlers don't run and the exception reaches the publisher.
- **Queries:** a query handler may return `null`.
- **Message context:** while a handler runs, `MessageContext.Current.MessageId` holds a new ID for the message being handled. Messages the handler sends through a broker record that ID as their CloudEvents `causationid`; see [Causation](../../README.md#causation). One ID is shared by all handlers of the same publish.

## Combining with broker transports

In-process routes share one router with the broker transports. Each message type is routed by exactly one transport:

```csharp
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess => inProcess.RegisterHandlersFromAssembly(typeof(CreateDinnerHandler).Assembly));

    options.UseRabbitMq(rabbitMqConnectionString, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");
    });
});
```

See the [Azure Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md) and [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md) guides.

## Errors

| Situation | Thrown | Message |
|---|---|---|
| No handler registered for a routed command or query | During `AddRoute66` | `No command handler registered for command type <FullName>` (or `query`) |
| More than one handler registered for a command or query | During `AddRoute66` | `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` |
| The same message type routed twice, by any transports | During `AddRoute66` | `Multiple routes registered for command type <FullName>. Exactly one route is required.` |
| Sending, querying or publishing a type with no route | At dispatch | `No route found for command type <FullName>` (or `query`, `event`) |

All of these are `InvalidOperationException`.
