# Route66 InProcess transport

Dispatches commands, queries and events to handlers in the same process, through the .NET dependency injection container. Messages aren't serialized and never leave the process, so there's nothing to name on the wire and nothing to configure on a broker.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.InProcess` | `InProcessCommandTransport`, `InProcessQueryTransport`, `InProcessEventTransport` |
| `Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection` | `UseInProcess` and `Route66InProcessOptions` |

Messages, handlers and routers are described in the [main README](../../README.md).

## Quick start

```csharp
// Select local routes and register their handlers as transient.
services.AddRoute66(options =>
{
    options.UseInProcess(inProcess =>
    {
        inProcess.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>().FromDependencyInjection();
        inProcess.Receive<GetDinner>().WithHandler<GetDinnerHandler>().FromDependencyInjection();
        inProcess.Receive<DinnerCreated>().WithHandler<DinnerCreatedAuditHandler>().FromDependencyInjection();
    });
});
```

```csharp
// Inject ICommandRouter, IQueryRouter, IEventRouter, or IRoute66Router for all three.
await commandRouter.SendAsync(new CreateDinner(dinnerId), cancellationToken);
DinnerDetails details = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(new GetDinner(dinnerId), cancellationToken);
await eventRouter.PublishAsync(new DinnerCreated(dinnerId), cancellationToken);
```

## Options

`UseInProcess(Action<Route66InProcessOptions> configure)` runs `configure` once, then adds an in-process route for every message type it registered.

When `AddRoute66` was given configuration, the routes are added only once the whole `AddRoute66` callback has finished, so that configured routes can name message types by their wire names. That's when a clash with another transport's route for the same type is reported, rather than at the `UseInProcess` call itself.

| `Route66InProcessOptions` member | What it does |
|---|---|
| `Receive<TMessage>().WithHandler<THandler>().FromDependencyInjection()` | Routes one message locally and registers the handler as transient; repeat `WithHandler` for events with several handlers |
| `Receive<TMessage>().FromDependencyInjection()` | Routes one message locally using a handler already in DI, including a saga adapter |
| `RegisterHandlersFor<TMessage>()` | Routes one message type in-process |
| `RegisterHandlersFromAssembly(Assembly assembly)` | Routes every message type that a handler class in `assembly` handles |

The receive and legacy registration methods can be combined. Within one `UseInProcess` call, registering a message type again is ignored — but only within that call. A second `UseInProcess`, or a second `AddRoute66`, adds to the same router, so registering the same type there is a second route for it, and fails with `Multiple routes registered for…`.

`Receive<T>()` uses the same local route rules. `WithHandler<THandler>()` registers only the handler contract for `T`; the handler must implement that contract. Repeating the same typed implementation does not add another service, and an existing typed registration retains its lifetime. A `WithHandler` declaration without `FromDependencyInjection()` fails during `AddRoute66`.

A type that implements two message interfaces, say `ICommand` and `IEvent`, is routed as both, because each is checked on its own. That's rarely what's wanted: pick one.

### `RegisterHandlersFor<TMessage>()`

What it checks depends on the kind of message:

| `TMessage` is | Handlers required | When they must be registered |
|---|---|---|
| `ICommand` | Exactly one `ICommandHandler<TMessage>` | Before `AddRoute66` finishes; checked once its configuration has run, so a saga registered later in the same call counts |
| `IQuery<TResult>` | Exactly one `IQueryHandler<TMessage, TResult>` | Before `AddRoute66` finishes; checked the same way |
| `IEvent` | Any number, including none | Any time before the event is published; they're resolved per publish |

- The check counts registrations of the handler interface. `services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>()` counts; `services.AddTransient<CreateDinnerHandler>()` doesn't.
- Any lifetime works: transient, scoped or singleton.
- A type that isn't a command, query or event adds no route.
- Event handlers run in the order the container enumerates them, which is registration order for ordinary registrations. Decorators or open-generic registrations can change it, so don't depend on the order for correctness.

### `RegisterHandlersFromAssembly(Assembly assembly)`

```csharp
options.UseInProcess(inProcess =>
{
    inProcess.RegisterHandlersFromAssembly(typeof(CreateDinnerHandler).Assembly);
});
```

- Finds every concrete, non-generic class in `assembly` that implements `ICommandHandler<>`, `IQueryHandler<,>` or `IEventHandler<>`. It then calls `RegisterHandlersFor` for each message type those classes handle, so the same checks apply.
- It only adds routes. The handlers must still be registered in the container, by hand or with a scanning library. A handler class that's in the assembly but not in the container fails the check for commands and queries.
- It reflects over every type in the assembly, so an assembly with types it can't load throws `ReflectionTypeLoadException` here rather than at first use.
- Message types with no handler class in the assembly aren't routed. That leaves them free for a broker transport, for example commands that another service handles.

### From configuration

When `AddRoute66` was given configuration, `UseInProcess()` also reads its `InProcess` section. There `MessageTypes` lists messages to dispatch in-process, by their CloudEvents type names, like `RegisterHandlersFor<T>()` does in code:

```json
"InProcess": { "MessageTypes": [ "com.late4dtrain.get_menu", "com.late4dtrain.dinner_is_ready" ] }
```

`MessageTypes` is the only key this section takes; any other stops the application at startup, naming its path. So does a name that matches no message type, or more than one.

See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for how names are found.

## How dispatch works

- **Scope:** each `SendAsync`, `QueryAsync` and `PublishAsync` creates a new DI scope and resolves the handlers from it. Scoped dependencies such as a `DbContext` get one instance per dispatch, disposed when the dispatch ends.
- **Completion:** the call completes when the handler does, and the cancellation token is passed to the handler.
- **Exceptions:** an exception from a handler reaches the caller unchanged.
- **Events:** event handlers run one after another, in the order they were registered. If one throws, the remaining handlers don't run and the exception reaches the publisher.
- **Queries:** a query handler may return `null`.
- **Context:** each handler receives an `IMessageContext<T>` (an `IQueryContext<T>` for a query) holding the message, a new message ID, and its correlation and causation IDs. All handlers of one publish share the same context. Messages sent while a handler runs continue its conversation, through the context or through any router; see [Correlation and causation](../../README.md#correlation-and-causation).

## Scheduling

`ScheduleSendAsync` and `SchedulePublishAsync` (see [Scheduling](../../README.md#scheduling)) hold the message in memory and dispatch it when its time comes. It is dispatched exactly as an immediate message would be: in a new DI scope and message context, and to every event handler in registration order.

- **Not durable:** the application holds the messages, so any still waiting when it stops or crashes are lost. At a clean shutdown, a warning reports how many were dropped. Use a broker transport when a scheduled message must survive a restart.
- **Errors are logged, not thrown:** nothing awaits a scheduled handler. Its exception is logged at `Error` level (event 2003, `ScheduledMessageFailed`) in the category `Late4dTrain.Route66.InProcess.InProcessScheduler`, and later messages still run. Without logging registered, the exception is discarded.
- **Withdrawing:** `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` withdraw the message and return `true` until its handlers start. After that, or for an ID that isn't known or belongs to another message type, they return `false`. IDs are GUIDs that only the running application knows, but in-process messages don't outlive it anyway. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).
- **Handler cancellation token:** the handler gets a token that is cancelled when the application shuts down. The token passed to `ScheduleSendAsync` only cancels the scheduling itself.
- **Shutdown:** disposing the service provider drops the waiting messages and waits for the scheduled handlers that are already running. Messages that were withdrawn aren't counted as dropped.
- **Clock:** delays are measured with the `TimeProvider` registered in the container, if there is one, which is also what a test can replace with a `FakeTimeProvider` to move time forward. Long delays are fine: the scheduler waits in steps of at most 30 days.
- **A time already past** isn't an error. `ScheduleSendAsync(message, deliverAt)` with a `deliverAt` that has gone dispatches at once, on a background task — so, like any scheduled message, its handler's exception is logged rather than thrown to the caller. Only the `TimeSpan` overload rejects a negative delay.
- **After shutdown:** scheduling once the scheduler has been disposed throws `ObjectDisposedException`. A handler still running during shutdown can see this.

`UseInProcess` registers the scheduler, `InProcessScheduler`, as a singleton.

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

## Logging

- **Handling:** each message's handlers run inside a logging scope with its `MessageType`, `MessageId`, `CorrelationId` and `CausationId`, so whatever your handlers log carries them. Route66 logs each message's handling at `Debug`, with how long it took.
- **Scheduler:** it logs scheduling and cancelling at `Debug`, and a failed scheduled handler at `Error`. Messages still waiting at shutdown are logged at `Warning`, since they're dropped.
- **Content:** message contents are never logged.
- **Your own exceptions:** a handler's exception from `SendAsync`, `PublishAsync` or `QueryAsync` reaches your code, and Route66 doesn't log it as well.

See [Logging](../../README.md#logging) for the categories and the event IDs (2000–2999 for this package).

## Tracing and metrics

Each message's handlers run inside a `handle {message type}` span, which is a child of the span the message was sent from, and record `route66.handler.duration`. An event published from a command's handler is handled inside the command's span. See [Tracing and metrics](../../README.md#tracing-and-metrics).

## Errors

| Situation | Thrown | Message |
|---|---|---|
| No handler registered for a routed command or query | During `AddRoute66` | `No command handler registered for command type <FullName>` (or `query`) |
| More than one handler registered for a command or query | During `AddRoute66` | `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` |
| The same message type routed twice, by any transports | During `AddRoute66` | `Multiple routes registered for command type <FullName>. Exactly one route is required.` |
| Sending, querying or publishing a type with no route | At dispatch | `No route found for command type <FullName>` (or `query`, `event`) |

All of these are `InvalidOperationException`.

| Situation | Thrown | Exception |
|---|---|---|
| Scheduling with a negative `TimeSpan` | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` The `DateTimeOffset` overload doesn't check, and a past time delivers at once. |
| Scheduling after the scheduler is disposed | When scheduling | `ObjectDisposedException` |
| A key under `InProcess` other than `MessageTypes` | During `AddRoute66` | `InvalidOperationException` naming the setting's path |
| A `MessageTypes` name matching no type, or several | During `AddRoute66` | `InvalidOperationException` naming the setting and the names it matched |
| `RegisterHandlersFromAssembly` on an assembly with unloadable types | During `AddRoute66` | `ReflectionTypeLoadException` |
