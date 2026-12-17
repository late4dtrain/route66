# Route66 Direct transport

Dispatches commands, queries and events to handlers in the same process, through the .NET dependency injection container. Messages aren't serialized and never leave the process, so there's nothing to name on the wire and nothing to configure on a broker.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.Direct` | `DirectCommandTransport`, `DirectQueryTransport`, `DirectEventTransport` and `DirectScheduler` |
| [`Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection`](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md) | `UseDirect`, `Route66DirectOptions` and a complete console example |

Messages, handlers and routers are described in the [main README](../../README.md).

## Quick start

```csharp
using Late4dTrain.Route66.DependencyInjection;

services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>();
        direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
        direct.Receive<DinnerCreated>()
            .WithHandler<DinnerCreatedAuditHandler>()
            .WithHandler<DinnerCreatedProjectionHandler>();
    });
});
```

```csharp
// Inject ICommandRouter, IQueryRouter, IEventRouter, or IRoute66Router for all three.
await commandRouter.SendAsync(new CreateDinner(dinnerId), cancellationToken);
await commandRouter.ScheduleSendAsync(new CreateDinner(nextDinnerId), TimeSpan.FromMinutes(5), cancellationToken);
DinnerDetails details = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(new GetDinner(dinnerId), cancellationToken);
await eventRouter.PublishAsync(new DinnerCreated(dinnerId), cancellationToken);
await eventRouter.SchedulePublishAsync(new DinnerCreated(nextDinnerId), TimeSpan.FromMinutes(5), cancellationToken);
```

Both `DinnerCreated` handlers run sequentially in one process for each publication. The [Direct demo](../../demo/direct/README.md) shows the complete setup, including a saga.

## Options

`UseDirect()` accepts an optional callback. `Receive<TMessage>()` selects the local routes, so the quick start can dispatch both immediate and scheduled messages without additional declarations.

When `AddRoute66` was given configuration, the routes are added only once the whole `AddRoute66` callback has finished, so that configured routes can name message types by their wire names. That's when a clash with another transport's route for the same type is reported, rather than at the `UseDirect` call itself.

| `Route66DirectOptions` member | What it does |
|---|---|
| `Receive<TMessage>().WithHandler<THandler>()` | Selects Direct routes for the message's implemented kinds and registers the inferred handler as transient |
| `Receive<TMessage>()` | Selects Direct routes and uses handlers already in DI, including saga adapters |
| `Send<TCommand>()` | Declares a Direct command route; handlers are registered through `Receive<TCommand>()` or directly in DI |
| `ScheduleSend<TCommand>()` | Names scheduled command use; shares the `Send<TCommand>()` route |
| `Publish<TEvent>()` | Declares a Direct event route; handlers are registered through `Receive<TEvent>()` or directly in DI |
| `SchedulePublish<TEvent>()` | Names scheduled event use; shares the `Publish<TEvent>()` route |
| `Query<TQuery>()` | Declares a Direct query route; `TQuery` must implement `IQuery<TResult>`, and its handler is registered through `Receive<TQuery>()` or directly in DI |

Within one `UseDirect` call, declaring the same route again is ignored — but only within that call. A second `UseDirect`, or a second `AddRoute66`, adds to the same router, so registering that route again fails with `Multiple routes registered for…`.

`Receive<TMessage>()` selects every Direct route implemented by that message; use `Send`, `Publish`, or `Query` to name one route kind explicitly. Declaring the same kind more than once in one `UseDirect` block keeps one route. This lets a block show both what it receives and what it sends, publishes, queries, or schedules in a mixed setup.

`ScheduleSend<TCommand>()` and `SchedulePublish<TEvent>()` select the same routes as `Send<TCommand>()` and `Publish<TEvent>()`. They make scheduled use visible in configuration; they don't create separate scheduled-only routes. At runtime, call `ScheduleSendAsync` or `SchedulePublishAsync`. Either the immediate or scheduled call can use the route.

Pair `WithHandler<THandler>()` only with `Receive<TMessage>()`. It infers one handler contract, checking command, query and event in that order. For a type with multiple kinds, register any other handler interfaces directly in DI. The handler must be a concrete, closed implementation of the inferred interface. Route66 adds these registrations after the `AddRoute66` callback and before resolving configured names. An existing unkeyed registration of the same interface and implementation type keeps its lifetime.

### Handler rules

For each Direct route, the required handler count depends on the message kind:

| `TMessage` is | Handlers required | When they must be registered |
|---|---|---|
| `ICommand` | Exactly one `ICommandHandler<TMessage>` | Before `AddRoute66` finishes; checked once its configuration has run, so a saga registered later in the same call counts |
| `IQuery<TResult>` | Exactly one `IQueryHandler<TMessage, TResult>` | Before `AddRoute66` finishes; checked the same way |
| `IEvent` | Any number, including none | Any time before the event is published; they're resolved per publish |

- The check counts registrations of the handler interface. `services.AddTransient<ICommandHandler<CreateDinner>, CreateDinnerHandler>()` counts; `services.AddTransient<CreateDinnerHandler>()` doesn't.
- Any lifetime works: transient, scoped or singleton.
- `Receive<TMessage>()` rejects a type that implements only `IMessage`. Use `ICommand`, `IQuery<TResult>` or `IEvent`.
- Event handlers run in the order the container enumerates them, which is registration order for ordinary registrations. Decorators or open-generic registrations can change it, so don't depend on the order for correctness.

### From configuration

When `AddRoute66` was given configuration, `UseDirect()` also reads its `Direct` section. There `MessageTypes` explicitly lists messages to dispatch directly, by their CloudEvents type names:

```json
{
  "Route66": {
    "MessageTypePrefix": "com.late4dtrain",
    "Direct": { "MessageTypes": [ "com.late4dtrain.get_menu", "com.late4dtrain.dinner_is_ready" ] }
  }
}
```

Pass `configuration.GetSection("Route66")` to `AddRoute66` and call `options.UseDirect()`. Register the handlers in code. This example assumes the types are `GetMenu` and `DinnerIsReady` with no overriding `[MessageType]`.

`MessageTypes` is the only key this section takes; any other stops the application at startup, naming its path. So does a name that matches no message type, or more than one.

See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for how names are found.

## How dispatch works

With the optional [ordinary handler outbox](../Late4dTrain.Route66.Outbox/README.md), `SendAsync` and `PublishAsync` inside an enrolled handler finish when buffered. Direct handlers for those messages run after commit. If a child fails, the worker can resume delivery later. Calls through the handler context and the injected router share the same capture across awaits. A nested Direct dispatch has its own scope and capture. Queries, scheduling and scheduled-message withdrawal remain immediate.

With the [inbox](../Late4dTrain.Route66.Inbox/README.md), sends and publishes still run immediately. A failed parent can roll back its enlisted writes and receipt while its child has already completed. A nested delivery that would wait on a receipt reserved by its caller fails with `InvalidOperationException`. Let the router assign a fresh message ID to each new message. A distinct nested write may need another pooled database connection while the parent remains open.

Direct bypasses the broker cache. It uses the original message ID for durable duplicate detection. On a repeated delivery protected by an ordinary receipt, [saga recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) retries only pending sends belonging to that input.

- **Scope** — Each dispatch attempt creates a DI scope. Scoped dependencies such as a `DbContext` are disposed before the next attempt.
- **Completion:** the call completes when the handler does, and the cancellation token is passed to the handler.
- **Exceptions** — Direct propagates the original failure to its caller. With [recoverability](../../README.md#handler-retries-and-recoverability) enabled, the caller waits for retries and receives the last exception if all attempts fail. This also applies to queries. Scheduled dispatch logs the final failure.
- **Events** — Subscribers run in registration order until one throws. A local retry starts again with the first subscriber, so make side effects idempotent.
- **Queries:** a query handler may return `null`.
- **Context:** each handler receives an `IMessageContext<T>` (an `IQueryContext<T>` for a query) holding the message, a new message ID, and its correlation and causation IDs. All handlers of one publish share the same context. Messages sent while a handler runs continue its conversation, through the context or through any router; see [Correlation and causation](../../README.md#correlation-and-causation).

## Scheduling

`ScheduleSendAsync` and `SchedulePublishAsync` (see [Scheduling](../../README.md#scheduling)) hold the message in memory and dispatch it when its time comes. Declare the corresponding route with `ScheduleSend<TCommand>()` or `SchedulePublish<TEvent>()` to make that intent visible in `UseDirect`; these declarations share routes with `Send` and `Publish`. The message is dispatched exactly as an immediate message would be: in a new DI scope and message context, and to every event handler in registration order.

- **Not durable:** the application holds the messages, so any still waiting when it stops or crashes are lost. At a clean shutdown, a warning reports how many were dropped. Use a broker transport when a scheduled message must survive a restart.
- **Errors are logged, not thrown:** nothing awaits a scheduled handler. Its exception is logged at `Error` level (event 2003, `ScheduledMessageFailed`) in the category `Late4dTrain.Route66.Direct.DirectScheduler`, and later messages still run. Without logging registered, the exception is discarded.
- **Withdrawing:** `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` withdraw the message and return `true` until its handlers start. After that, or for an ID that isn't known or belongs to another message type, they return `false`. IDs are GUIDs that only the running application knows, but direct messages don't outlive it anyway. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).
- **Handler cancellation token:** the handler gets a token that is cancelled when the application shuts down. The token passed to `ScheduleSendAsync` only cancels the scheduling itself.
- **Shutdown:** disposing the service provider drops the waiting messages and waits for the scheduled handlers that are already running. Messages that were withdrawn aren't counted as dropped.
- **Clock:** delays are measured with the `TimeProvider` registered in the container, if there is one, which is also what a test can replace with a `FakeTimeProvider` to move time forward. Long delays are fine: the scheduler waits in steps of at most 30 days.
- **A time already past** isn't an error. `ScheduleSendAsync(message, deliverAt)` with a `deliverAt` that has gone dispatches at once, on a background task — so, like any scheduled message, its handler's exception is logged rather than thrown to the caller. Only the `TimeSpan` overload rejects a negative delay.
- **After shutdown:** scheduling once the scheduler has been disposed throws `ObjectDisposedException`. A handler still running during shutdown can see this.

`UseDirect` registers the scheduler, `DirectScheduler`, as a singleton.

## Combining with broker transports

Direct and broker transports share one router. Each combination of message type and operation kind has one outgoing route. A broker receive declaration can coexist with a Direct route for the same message. Both use the same registered handlers.

```csharp
services.AddRoute66(options =>
{
    options.UseDirect(direct =>
    {
        direct.Receive<CreateDinner>().WithHandler<CreateDinnerHandler>();
        direct.Send<CreateDinner>();
    });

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
| A second route for the same kind and type outside the original Direct block | During `AddRoute66` | `Multiple routes registered for command type <FullName>. Exactly one route is required.` |
| Sending, querying or publishing a type with no route | At dispatch | `No route found for command type <FullName>` (or `query`, `event`) |

All of these are `InvalidOperationException`.

| Situation | Thrown | Exception |
|---|---|---|
| Scheduling with a negative `TimeSpan` | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` The `DateTimeOffset` overload doesn't check, and a past time delivers at once. |
| Scheduling after the scheduler is disposed | When scheduling | `ObjectDisposedException` |
| A key under `Direct` other than `MessageTypes` | During `AddRoute66` | `InvalidOperationException` naming the setting's path |
| A `MessageTypes` name matching no type, or several | During `AddRoute66` | `InvalidOperationException` naming the setting and the names it matched |

## Testing

[Direct tests](../Late4dTrain.Route66.Direct.Tests/README.md) exercise registration, handler scopes, error propagation and scheduling without any external services. Use a fake `TimeProvider` to advance scheduled messages deterministically.
