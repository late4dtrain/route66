# Feature plan: explicit Direct dispatch and handler registration

Status: implemented, 31 October 2026.

This plan revises the Direct API described in [unified handler registration](unified-handler-registration.md). Direct keeps `Receive<T>()` for local route and handler declarations, and adds operation-specific route declarations so mixed configurations show whether a message is received, sent, published, queried, or scheduled through Direct.

## Recommendation

Keep `Receive<T>()` without a terminal `FromDirect()` call. Pair handler registration only with `Receive`; declare operations separately:

```csharp
direct.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>();
direct.Receive<CookDinner>().WithHandler<CookDinnerHandler>();
direct.Receive<ServeDinner>().WithHandler<ServeDinnerHandler>();
direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
direct.Receive<DinnerCooked>().WithHandler<DinnerBoardProjection>();
direct.Receive<DinnerReviewed>().WithHandler<DinnerBoardProjection>();
direct.Receive<DinnerReviewed>().WithHandler<ChefHandler>();

direct.Send<OrderDinner>();
direct.Send<CookDinner>();
direct.ScheduleSend<ServeDinner>();
direct.Query<GetDinner>();
direct.Publish<DinnerReviewed>();
direct.SchedulePublish<DinnerCooked>();
```

`Receive<T>()` selects Direct routes for the supported message kinds implemented by `TMessage`; only it can be paired with `WithHandler<THandler>()` to register a transient handler. `Send`, `Publish`, and `Query` each select one kind explicitly. `ScheduleSend` and `SchedulePublish` name scheduled use while selecting the same command/event route as their immediate counterparts. Operation declarations do not register handlers.

Remove `FromDirect()`, but keep Direct's `Receive<T>()`. In a mixed setup, Direct's route declarations state their intent alongside broker `Send`/`Publish`/`Query` and `Receive` declarations. At runtime, scheduling remains explicit through `ScheduleSendAsync` for commands and `SchedulePublishAsync` for events. Those calls use the same route as immediate dispatch. Broker transports retain their outgoing `.To(...)` and incoming `Receive<T>().WithHandler<THandler>().From(...)` chains.

The package is unpublished, so implement this as an API replacement without obsolete aliases or compatibility shims.

## Findings in the current code

| Area | Current behavior | Implication |
| --- | --- | --- |
| [Direct options](../src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/Route66DirectOptions.cs) and [receive builder](../src/Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/DirectReceiveRouteBuilder.cs) | The former `FromDirect()` call marked handler registration complete and added the local route. | Keep `Receive<T>()` as the only handler declaration; operation-specific methods state route intent. |
| [Shared handler registration](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66HandlerRegistration.cs) | Completed registrations reject further `WithHandler` calls; incomplete registrations with handlers fail. | Direct needs completion at the end of configuration so multiple event handlers can be collected. Broker source validation must continue to work. |
| [Registration orchestration](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66Builder.cs) | Handler registrations run before configuration name lookup, followed by registration checks. | Automatic handlers, configured routes, and sagas can continue to work regardless of transport/saga order within one `AddRoute66` callback. |
| [Route registry](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66RouteRegistry.cs) and [router](../src/Late4dTrain.Route66.Core/Routing/Route66Router.cs) | Commands, events, and queries each have a route per message type. Immediate and scheduled command/event operations use the same route. | `Send` and `Publish` declarations cover both immediate and scheduled dispatch. |
| [Saga registration](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaRegistration.cs) | `StartsWith` and `ContinuesWith` register transient handler adapters. | A bare Direct receive/operation declaration can use a saga adapter without declaring another handler. |
| [Direct demo controller](../demo/direct/Route66.Demo.Direct/Controllers/DinnersController.cs), [cooking handler](../demo/direct/Route66.Demo.Direct/Handlers/CookDinnerHandler.cs), and [dinner saga](../demo/direct/Route66.Demo.Direct/Sagas/DinnerSaga.cs) | They already schedule serving, publish a delayed cooking event, and schedule/cancel a saga check. | Declare their Direct routes and make the scheduling walkthrough explicit. |

The broker options currently expose `Send`, `Publish`, `Query`, and `Receive`. Scheduling is provided by the runtime router's `ScheduleSendAsync` and `SchedulePublishAsync` methods and uses the configured command/event routes. There is no separate broker `Schedule...` registration method. Direct configuration should follow this same separation between route registration and when a caller dispatches the message.

## Proposed API and behavior

Keep `DirectReceiveRouteBuilder` for `Receive<TMessage>()`; it exposes chainable `WithHandler<THandler>()`, with the existing `class` constraint and validation against the inferred handler contract. Operation declarations are route-only methods.

| Declaration | Message requirement | Route selected |
| --- | --- | --- |
| `Send<TCommand>()` | `TCommand : ICommand` | Direct command route |
| `ScheduleSend<TCommand>()` | `TCommand : ICommand` | Same Direct command route as `Send<TCommand>()` |
| `Publish<TEvent>()` | `TEvent : IEvent` | Direct event route |
| `SchedulePublish<TEvent>()` | `TEvent : IEvent` | Same Direct event route as `Publish<TEvent>()` |
| `Query<TQuery>()` | `TQuery : IMessage`, validated as `IQuery<TResult>` | Direct query route; infer `TResult` |
| `Receive<TMessage>()` | `TMessage : IMessage` | Direct route for each supported message kind implemented by the type |

`Receive<TMessage>()` is valid without `WithHandler` when services are registered elsewhere. Operation methods do not take handlers. For example:

```csharp
direct.Send<CheckOnDinner>();
```

The dinner saga mapping supplies this command's handler, and the runtime can schedule a `CheckOnDinner` through that same route. An ordinary manually registered handler works the same way. A command or query with no handler still fails the existing check at the end of `AddRoute66`; an event with no handlers remains valid.

There is no Direct `To(...)`, `FromDirect()`, or generic `Schedule<TMessage>()` method. `ScheduleSend<T>()` and `SchedulePublish<T>()` select the same routes as their immediate counterparts; they don't create scheduled-only routes. Queries cannot be scheduled.

### Scheduling semantics

The configuration methods declare routes; they do not dispatch a message or start a timer. Scheduling belongs to runtime dispatch, and its call keeps the command/event distinction explicit:

```csharp
var scheduled = await commands.ScheduleSendAsync(
    new ServeDinner(dinnerId),
    TimeSpan.FromSeconds(5),
    cancellationToken);

var cancelled = await commands.CancelScheduledSendAsync<ServeDinner>(
    scheduled.Id, cancellationToken);
```

`ScheduleSendAsync` uses the command route declared by `Send<T>()`, `ScheduleSend<T>()`, or `Receive<T>()`; `SchedulePublishAsync` uses the event route declared by `Publish<T>()`, `SchedulePublish<T>()`, or `Receive<T>()`. A route supports both immediate and scheduled runtime calls. This preserves the current transport contract and avoids separate immediate and scheduled routes for one message type. A generic `ScheduleAsync` would hide whether delivery invokes one command handler or publishes to all event handlers, so retain the two explicit runtime methods.

Preserve the existing [Direct scheduler](../src/Late4dTrain.Route66.Direct/DirectScheduler.cs) behavior: delivery through the normal handler pipeline, correlation captured at scheduling time, cancellation before execution, background failure logging, and pending messages lost when the application shuts down. The registration change adds no persistence or recurring jobs.

## Registration implementation

1. Keep `DirectReceiveRouteBuilder` without `FromDirect()`. `Receive<TMessage>()` declares local routes and collects optional handlers. Add route-only `Send<TCommand>()`, `Publish<TEvent>()`, `Query<TQuery>()`, `ScheduleSend<TCommand>()`, and `SchedulePublish<TEvent>()` methods to `Route66DirectOptions`.
2. Have `Receive<TMessage>()` preserve its local route selection. Operation-specific declarations select only their named command, event, or query route; use the shared query recognition helper for `Query<T>()`, and fail a non-query during configuration.
3. Keep the existing per-options deduplication. Repeated declarations and overlap with configuration select one route within that options instance. Keep duplicate-route failures across separate `UseDirect` blocks, repeated `AddRoute66` calls, or another outgoing transport registration.
4. Continue collecting handler declarations and validating their contracts through the shared registration machinery. In Direct's `WhenRegisteringHandlers` step, complete its collected declarations and register their services. Do not call `Complete()` on the first `WithHandler`: that would prevent a second event handler from being added.
5. Preserve the ordering in `Route66Builder.Finish()`: register fluent handlers, resolve configured routes, then run handler-count and saga checks. Do not build a temporary service provider or instantiate handlers during setup.
6. Keep broker completion dependent on `.From(...)`. Removing Direct's terminal method must not allow an incomplete broker receive declaration to register a handler. Update shared diagnostics that currently suggest `FromDirect()`; Direct errors should describe the operation being configured, and broker errors should require `From(...)`.

### Rules to preserve

| Case | Required behavior |
| --- | --- |
| Direct command, including a scheduled command | Exactly one `ICommandHandler<T>` by the end of `AddRoute66`. |
| Direct query | Exactly one `IQueryHandler<T, TResult>` by the end of `AddRoute66`. |
| Direct event, including a scheduled event | Zero, one, or several `IEventHandler<T>` implementations; invoke all applicable handlers. |
| Newly declared handler | Register only the selected closed handler contract as transient; the application registers its dependencies. |
| Existing typed registration of the same contract/implementation pair | Reuse it and preserve its lifetime. |
| Repeated automatic registration of the same pair | Do not add another descriptor. |
| Distinct command/query implementations, or an ordinary handler plus a saga adapter | Preserve the duplicate-handler error; do not conceal it with service-type-only `TryAdd`. |
| Factories, instances, decorators, or keyed registrations | Preserve current handling and validation. Do not infer implementation identity or silently suppress a descriptor. |
| Invalid handler type | Reject an abstract, open, or incompatible implementation before adding its service descriptor. |
| Event handlers added after registration | Continue resolving handlers at dispatch time, including applicable later additions. |

Routing declarations select the transport used by the router. Handler resolution remains shared DI resolution by message contract. Declaring a handler in `UseDirect` does not isolate it from broker deliveries of the same message type.

A Direct outgoing route and a broker outgoing route for the same message type must still conflict. A broker **incoming** `Receive<T>()` can coexist with a Direct outgoing route; receiving does not itself add an outgoing route. Existing handler-count checks apply to their shared services.

### Sagas and configuration

Keep saga routing explicit. Saga mappings supply their adapters; Direct operation declarations select the route. Do not register a saga class as an ordinary handler or create an extra adapter from `WithHandler`.

Keep `Route66:Direct:MessageTypes` in this iteration. Translate its entries into the same internal command/event/query route collections and preserve unknown-setting validation and message-name lookup. This request changes the fluent API; the configuration section already identifies Direct transport ownership. A message configured there can still be scheduled through the runtime router.

Code and JSON route declarations must deduplicate within the same options instance. Fluent handler declarations must remain visible before configuration resolves message names.

## Demo changes

### Direct dinner demo

Replace the Direct block in [Program.cs](../demo/direct/Route66.Demo.Direct/Program.cs) with:

```csharp
route66.UseDirect(direct =>
{
    direct.Receive<OrderDinner>().WithHandler<OrderDinnerHandler>();
    direct.Receive<CookDinner>().WithHandler<CookDinnerHandler>();
    direct.Receive<ServeDinner>().WithHandler<ServeDinnerHandler>();
    direct.Receive<GetDinner>().WithHandler<GetDinnerHandler>();
    direct.Receive<DinnerOrdered>().WithHandler<DinnerBoardProjection>();
    direct.Receive<DinnerCooked>().WithHandler<DinnerBoardProjection>();
    direct.Receive<DinnerServed>().WithHandler<DinnerBoardProjection>();
    direct.Receive<DinnerReviewed>().WithHandler<DinnerBoardProjection>();
    direct.Receive<DinnerReviewed>().WithHandler<ChefHandler>();
    direct.Receive<CheckOnDinner>();

    direct.Send<OrderDinner>();
    direct.Send<CookDinner>();
    direct.ScheduleSend<ServeDinner>();
    direct.Query<GetDinner>();
    direct.Publish<DinnerOrdered>();
    direct.SchedulePublish<DinnerCooked>();
    direct.Publish<DinnerServed>();
    direct.Publish<DinnerReviewed>();

    direct.ScheduleSend<CheckOnDinner>();
});
```

The existing `UseSagas` mapping continues to provide the `CheckOnDinner` command handler and the saga's event adapters. Preserve its ability to appear after `UseDirect` in the same callback. `ScheduleSend` and `SchedulePublish` make the scheduled routes visible; each still shares the same route with its immediate counterpart.

Use the existing endpoints and handlers for a complete scheduling demonstration:

1. Order a dinner. `CookDinnerHandler` schedules `DinnerCooked`; the board becomes cooked after the delay.
2. Call `POST /dinners/{id}/serve?inSeconds=5`. Show the response's `scheduledMessageId` and `deliverAt`, then observe serving after the delay.
3. On another dinner, schedule serving with a longer delay and cancel using `DELETE /dinners/{id}/serve/{scheduledMessageId}`. Show that serving does not happen after the original due time. Keep the delay long enough to make manual cancellation practical.
4. Show the saga's scheduled `CheckOnDinner` route using its automatically registered adapter and its cancellation when the dinner is served.

Update the [HTTP requests](../demo/direct/Route66.Demo.Direct/Route66.Demo.Direct.http) and [demo README](../demo/direct/README.md) to present delivery and cancellation as separate runnable flows. Extend the existing Mermaid diagram with the Direct scheduler, the wait until due, and the cancellation branch. Keep message execution in controllers, handlers, and sagas; startup registration schedules no work.

Saga scheduling retains its existing immediate scheduling behavior. Do not change buffered saga `SendAsync`/`PublishAsync` operations into scheduling calls just to illustrate the registration syntax.

### Mixed and broker demos

Migrate the mixed API's Direct block to:

```csharp
route66.UseDirect(direct =>
{
    direct.Receive<TakeOrder>().WithHandler<TakeOrderHandler>();
    direct.Receive<OrderTaken>().WithHandler<OrderBoardProjection>();
    direct.Receive<TableServed>().WithHandler<OrderBoardProjection>();
    direct.Receive<GetOrder>().WithHandler<GetOrderHandler>();

    direct.Send<TakeOrder>();
    direct.Publish<OrderTaken>();
    direct.Publish<TableServed>();
    direct.Query<GetOrder>();
});
```

The mixed kitchen and bar already schedule their ready events through their brokers. Explain those runtime calls alongside the Direct scheduling example so the chosen transport is clear from each `Use...` block.

Change the Service Bus and RabbitMQ API demos' Direct `GetDinner` registrations to `Receive<GetDinner>().WithHandler<GetDinnerHandler>()` plus `Query<GetDinner>()`. Update all affected demo guides and diagrams. The Direct dinner demo is the primary walkthrough for Direct route declarations and scheduled runtime dispatch.

## Migration and verification

Keep Direct `Receive<T>()` as a local route declaration without `FromDirect()`. Add explicit `Send`, `Publish`, `Query`, `ScheduleSend`, and `SchedulePublish` declarations; schedule declarations select the same routes as immediate send/publish. Preserve the original unified-registration plan as implementation history and point it to this current API.

Rename `DirectFluentReceiveTests` to reflect dispatch registration. Replace its obsolete missing-`FromDirect` expectation with coverage that `WithHandler` works without a terminal method. Continue testing incomplete broker receive chains separately.

Use focused tests for the changed registration behavior:

- `Receive<T>()` selects its applicable routes; operation-specific methods select one kind. A bare declaration supports existing DI handlers and saga adapters, and registration itself executes no handlers.
- Multiple event `WithHandler` calls all participate, new services are transient, and scoped dependencies are resolved per dispatch.
- Missing or duplicate command/query handlers still fail. Events with no handlers succeed. Invalid handlers and invalid `Query<T>()` types fail during configuration.
- Repeated declarations, repeated handler pairs, and code/JSON overlap do not duplicate routes or handlers within one options block. Existing lifetimes are retained.
- Duplicate routes across separate Direct blocks, repeated `AddRoute66` calls, and Direct versus outgoing broker routes still fail. Incoming broker routes continue to coexist according to current rules.
- Saga mappings registered before or after Direct within one callback work; an ordinary command handler plus a saga adapter still fails uniqueness checks.
- Broker receives without `From(...)` still fail when they declare handlers; completing a source still registers their handlers normally.
- `ScheduleSend<T>()` and `SchedulePublish<T>()` support the runtime scheduler APIs, deliver only when due, publish to all event handlers, return cancellable IDs, and retain conversation metadata. Use the existing `FakeTimeProvider` scheduling fixtures rather than wall-clock sleeps.
- Exercise both immediate and scheduled runtime calls against the same Direct route to verify the documented shared-route behavior. Check both command scheduling and event scheduling.

Run the affected Direct, core, saga registration, broker fluent-receive, and mixed-routing tests, then build `src/Route66.slnx`. Reuse the existing scheduler behavior tests for cancellation, invalid delays, failure logging, and shutdown; add coverage only where the new registration paths need it. Manually exercise the Direct demo's delivery and cancellation flows and check its updated sequence diagram.

## Completion criteria

- Direct configuration keeps `Receive<T>()` and can name `Send`, `Publish`, `Query`, `ScheduleSend`, and `SchedulePublish` explicitly, with no terminal `FromDirect()` call.
- Only `Receive<T>()` attaches handlers; operation-specific methods are route-only and deduplicate the same route within one `UseDirect` block.
- Existing DI lifetimes, saga adapters, handler counts, mixed transport routing, and broker receive completion checks are preserved.
- The Direct demo visibly uses the scheduling registration methods and demonstrates delayed delivery and cancellation.
- Current docs describe the new API and the shared immediate/scheduled route semantics; the affected tests and solution build pass.

## Implementation record

- Kept Direct `Receive<T>()` for local routes and made it the only fluent method that can register handlers. Added route-only `Send<T>()`, `Publish<T>()`, `Query<T>()`, `ScheduleSend<T>()`, and `SchedulePublish<T>()` declarations. Matching route declarations deduplicate within one `UseDirect` block.
- Kept scheduling at runtime through `ScheduleSendAsync` and `SchedulePublishAsync`; scheduled and immediate operations share their command/event route. The Direct demo shows delayed delivery, cancellation, and the saga's scheduled command.
- Preserved handler-count checks, typed existing registrations and their lifetimes, duplicate detection, saga adapters, mixed routing, and broker receive completion requirements.
- Migrated Direct call sites, examples, and current documentation. The earlier [unified handler registration plan](unified-handler-registration.md) remains as implementation history for the previous API.

Verification: `dotnet build src/Route66.slnx --no-restore` succeeded with zero warnings or errors. The Direct suite passed 63 tests, Core passed 71, and the focused saga, Service Bus, and RabbitMQ registration/mixed-routing tests passed 2, 8, and 6 tests respectively. The Direct demo was updated and compiled as part of the solution; it was not manually launched against live infrastructure.
