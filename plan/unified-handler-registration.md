# Feature proposal: unified receive and handler registration

Status: implemented after approval, 31 October 2026.

Date: 31 October 2026.

Scope: unified fluent receive declarations and automatic transient handler registration, with existing shared DI dispatch.

## Outcome

The concern is valid. Route66 now provides a consistent `Receive<TMessage>()` vocabulary for in-process, Azure Service Bus, and RabbitMQ, and lets an explicit receive declaration register its handler as transient. It reuses the existing router, handler runner, and registration checks.

Two qualifications determine the design:

- `TMessage` identifies a message, not its implementation. Automatic handler registration needs an explicit handler type or an explicitly selected discovery mechanism. A bare `Receive<TMessage>()` cannot choose the handler reliably.
- Handlers currently belong to the application's shared DI container. Placing their declarations inside a transport block makes configuration easier to understand, but does not restrict a handler to messages arriving through that transport. Strict transport-specific dispatch is a separate, larger feature.

Saga handler registration is already automatic. The confusing extra in-process declaration in the demo selects the message route; it does not register the saga handler again.

The implemented version adds unified receive naming and explicit automatic transient registration, retains the existing shared dispatch semantics and handler-count rules, and keeps saga routing explicit. Transport-specific handler isolation remains a separate decision.

## Findings in the current implementation

| Area | Current behavior | Consequence |
| --- | --- | --- |
| In-process | `RegisterHandlersFor<T>()` and `RegisterHandlersFromAssembly(...)` select message types to route locally. Neither adds handler services. | The names suggest more DI registration than actually happens. Assembly scanning still requires separate DI registrations. |
| Azure Service Bus | `Receive<T>().From(queue)` or `.From(topic, subscription)` declares incoming messages and endpoints. | Handler services must already exist by the end of that `AddRoute66` call. |
| RabbitMQ | `Receive<T>().From(queue).BoundTo(exchange, key)` declares an incoming route and optional topology. | It has the same separate handler-registration requirement. |
| Sagas | `Add<TSaga, TState>()` registers the saga class; each `StartsWith`/`ContinuesWith` registers a command/event adapter as transient. | No separate `AddTransient` is needed for saga handlers. A route is still needed for each incoming message. |
| Dispatch | `HandlerRunner` creates a DI scope for each dispatch and resolves handlers by message contract. | Transient handlers can use scoped dependencies. Handler lookup does not filter by transport or endpoint. |
| Orchestration | `Finish()` runs configured steps, including steps added by other steps, then registration checks. | Transport and saga order within one callback can remain independent. |
| Router | Repeated `AddRoute66` calls share one route registry and one router. | Transport setup must remain additive; one transport must not replace another's router. |

Evidence:

- [In-process demo](../demo/inprocess/Route66.Demo.InProcess/Program.cs), [Service Bus setup](../demo/servicebus/Route66.Demo.ServiceBus.Kitchen/Route66Setup.cs), [RabbitMQ demo](../demo/rabbitmq/Route66.Demo.RabbitMq.Kitchen/Program.cs), and [mixed demo](../demo/mixed/Route66.Demo.Mixed.Api/Program.cs).
- [Route66InProcessOptions](../src/Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection/Route66InProcessOptions.cs) and [InProcessRoute66BuilderExtensions](../src/Late4dTrain.Route66.InProcess.Extensions.Microsoft.DependencyInjection/InProcessRoute66BuilderExtensions.cs).
- [ServiceBusReceiveRouteBuilder](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusReceiveRouteBuilder.cs) and [ServiceBusRoute66BuilderExtensions](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusRoute66BuilderExtensions.cs).
- [RabbitMqReceiveRouteBuilder](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqReceiveRouteBuilder.cs) and [RabbitMqRoute66BuilderExtensions](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqRoute66BuilderExtensions.cs).
- [SagaRegistration](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaRegistration.cs), [Route66SagaOptions](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/Route66SagaOptions.cs), and [SagaMessageHandlers](../src/Late4dTrain.Route66.Sagas/SagaMessageHandlers.cs).
- [Route66Builder](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66Builder.cs), [Route66ServiceCollectionExtensions](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66ServiceCollectionExtensions.cs), [Route66RouteRegistry](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/Route66RouteRegistry.cs), [HandlerRegistrationChecks](../src/Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/HandlerRegistrationChecks.cs), and [HandlerRunner](../src/Late4dTrain.Route66.Core/Handling/HandlerRunner.cs).

## Fluent API

The following examples use the implemented syntax. `WithHandler<THandler>()` supplies an implementation and requests transient registration. The terminal `From...` call completes the receive declaration.

```csharp
services.AddRoute66(route66 =>
{
    route66.UseInProcess(inProcess =>
    {
        inProcess.Receive<OrderDinner>()
            .WithHandler<OrderDinnerHandler>()
            .FromDependencyInjection();

        inProcess.Receive<GetDinner>()
            .WithHandler<GetDinnerHandler>()
            .FromDependencyInjection();

        inProcess.Receive<DinnerReviewed>()
            .WithHandler<DinnerBoardProjection>()
            .WithHandler<ChefHandler>()
            .FromDependencyInjection();

        // The saga mapping below provides this command's handler.
        inProcess.Receive<CheckOnDinner>().FromDependencyInjection();
    });

    route66.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<DinnerSaga, DinnerSagaState>()
            .Named(DinnerSaga.Name)
            .StartsWith<DinnerOrdered>(message => message.DinnerId)
            .ContinuesWith<DinnerCooked>(message => message.DinnerId)
            .ContinuesWith<DinnerServed>(message => message.DinnerId)
            .ContinuesWith<CheckOnDinner>(message => message.DinnerId);
    });
});
```

This is a registration excerpt: the full demo must also declare the other message routes and keep application dependencies such as `DinnerBoard` registered.

Broker applications use the same handler declaration before their existing source methods:

```csharp
serviceBus.Receive<OrderDinner>()
    .WithHandler<OrderDinnerHandler>()
    .From("order-dinner");

serviceBus.Receive<DinnerIsReady>()
    .WithHandler<DinnerIsReadyHandler>()
    .From("dinner-events", "kitchen");

rabbitMq.Receive<OrderDinner>()
    .WithHandler<OrderDinnerHandler>()
    .From("order-dinner");

rabbitMq.Receive<DinnerIsReady>()
    .WithHandler<DinnerIsReadyHandler>()
    .From("kitchen-dinner-events")
    .BoundTo("dinner-events", "dinner.ready");
```

These are alternatives in their respective applications, not instructions to register two different command handlers in one container.

`FromDependencyInjection()` is feasible as requested, with one naming caveat: DI supplies handlers, while queues and subscriptions supply incoming messages. All three transports use DI for execution. Document the method as selecting local dispatch through the container; do not add it to broker chains as though it were an alternative to choosing a queue.

An in-process receive declaration must also establish the local send/publish/query route, preserving what `RegisterHandlersFor<T>()` does today. Broker receive declarations remain incoming-only; they do not create outgoing `Send`, `Publish`, or `Query` routes.

### Existing DI registrations remain supported

```csharp
services.AddScoped<ICommandHandler<OrderDinner>, OrderDinnerHandler>();

services.AddRoute66(route66 => route66.UseInProcess(inProcess =>
    inProcess.Receive<OrderDinner>().FromDependencyInjection()));
```

Leaving out `WithHandler` means use the registered handler services, including saga adapters, factories, decorators, or custom lifetimes. The existing broker form `Receive<T>().From(...)` keeps that meaning. No assembly scan or implicit implementation choice occurs.

### Registration semantics

1. Register the closed handler contract for the selected message: `ICommandHandler<T>`, `IEventHandler<T>`, or `IQueryHandler<T, TResult>`. Infer `TResult` from the query contract, as broker query routing already does.
2. Validate that the implementation is a concrete, closed class implementing that contract. With the existing non-generic broker builders, this validation happens during registration; do not promise compile-time enforcement from `WithHandler<THandler>()` alone.
3. Register only the contract for this receive declaration. A projection handling several event types does not automatically register all its other contracts or create their routes.
4. New registrations default to transient. Application dependencies remain the application's responsibility. Do not instantiate handlers or build a temporary service provider during configuration.
5. Make repeated automatic registration of the same closed contract/implementation pair idempotent. Reuse an existing typed descriptor for that exact pair without changing its lifetime. Preserve existing duplicate descriptors so command/query checks still expose them.
6. Do not use a service-type-only `TryAddTransient` policy: it would hide a second command/query implementation and discard additional event handlers. Distinct implementations must remain visible to validation and event dispatch.
7. Do not execute factories or guess their implementation identity. Applications using factories, instances, or decorators should use the existing-DI form. Mixing an opaque descriptor with an automatic registration must not silently suppress either; normal handler-count rules still apply.
8. Repeated in-process declarations inside the same options block select one local route, while allowing several event implementations to be registered. Preserve duplicate-route errors across distinct transport registrations and `AddRoute66` calls.
9. Handler declarations take effect only for a completed receive binding. For the new API, diagnose a `WithHandler` chain that never chooses a source rather than silently adding an unused handler.

## Mixed transports: configuration ownership and execution

The proposed fluent shape places the message, implementation, and source together. For example, `TakeOrderHandler` can appear under `UseInProcess`, `DinnerIsReady` under Service Bus, and `DrinksAreReady` under RabbitMQ, matching the mixed demo.

However, a service registered as `IEventHandler<DinnerIsReady>` currently runs whenever this process dispatches that event, regardless of which configured receive endpoint supplied it. If the same event arrives over both brokers, each arrival resolves the same collection of handlers. Adding `WithHandler<A>()` under one transport and `WithHandler<B>()` under another would register both globally; it would not choose A for one source and B for the other.

The first version should preserve and document this behavior. `WithHandler` means “register this implementation here,” not “run only this implementation here.” Existing-DI receive declarations also resolve the complete applicable handler collection.

If strict transport ownership is required, the design must additionally carry a transport/endpoint identity into dispatch, select a handler set per binding, define how global DI handlers and saga adapters participate, and reconsider whether command/query uniqueness is global or per binding. That would affect `HandlerRunner` and incoming processing, not just registration. It needs a separate compatibility decision and test plan.

## Sagas

The requested DI behavior already exists:

- `Add<TSaga, TState>()` uses `TryAddTransient<TSaga>()`.
- `StartsWith<T>()` and `ContinuesWith<T>()` validate `ISagaHandler<TState, T>` and add transient `SagaCommandHandler` or `SagaEventHandler` adapters.
- The adapters participate in normal dispatch and handler-count checks. Do not register the saga class as an ordinary `ICommandHandler<T>`/`IEventHandler<T>` or add a second adapter from `Receive`.

The in-process demo previously used `RegisterHandlersFor<CheckOnDinner>()` because ordinary handler assembly scanning does not discover `ISagaHandler<,>` mappings. It now uses `Receive<CheckOnDinner>().FromDependencyInjection()`; the saga mapping continues to supply the adapter.

Keep routing explicit in the first version. Saga mappings cannot infer a broker, namespace, queue, subscription, or binding, and the mixed demo deliberately receives different saga messages over different transports. Automatically routing every saga message in-process could also conflict with an existing outgoing broker route.

A future convenience could attach an explicit receive binding to each saga mapping, or opt an entirely local saga into local routes. It must reuse the same registration pipeline, require explicit broker endpoints, avoid duplicate adapters/routes, and preserve command-handler uniqueness. This is optional routing convenience, not missing saga DI support.

## Rules to preserve

| Case | Required behavior |
| --- | --- |
| Locally handled or broker-received command | Exactly one registered `ICommandHandler<T>`; zero or multiple fails during registration checks. |
| Locally handled or broker-received query | Exactly one registered `IQueryHandler<T, TResult>`; zero or multiple fails. |
| Event | Zero, one, or multiple handlers allowed; dispatch invokes all registered handlers. |
| Saga command plus an ordinary command handler, or two saga command adapters | Counts as multiple command handlers and fails when that command is configured for handling. |
| Saga event plus ordinary handlers or other sagas | Allowed; all applicable adapters and handlers participate. |
| Saga mapping | Commands/events only; implementation must provide the matching saga interface, at least one starting mapping is required, duplicate mappings fail, and a state store is required. |
| Outgoing route | At most one configured transport per message type and message kind across the shared registry, including events. Dispatch without a route still fails. |
| Incoming broker route | Does not occupy an outgoing route slot. Sending/publishing and receiving the same type remains valid. |
| Broker query source | Preserve the Service Bus prohibition on receiving queries from topic subscriptions, plus existing query timeout and reply-address configuration rules. |

Several handlers for an event does not mean several outgoing routes for that event. Automatic DI registration must not accidentally introduce extra routes or swallow genuine conflicts.

The current checks count matching service descriptors at the end of each `AddRoute66` call. They do not continuously validate subsequent arbitrary changes to `IServiceCollection`, and earlier checks are not automatically rerun by later calls. Preserve the current timing in this feature; do not claim to validate the final container across all later mutations. Any stronger validation boundary should be a separately identified change.

## Integration with registration orchestration

Keep the shared registry and the existing deferred checks. The required ordering is:

1. Run the user's configuration callback once and collect completed receive bindings and handler declarations. Existing saga mapping registration can continue to add its descriptors during this callback.
2. Materialize all new automatic handler descriptors for this call.
3. Run existing `WhenConfigured` steps, including appended steps, to resolve configured message names and create routes/receive-loop registrations.
4. Run the existing command/query and saga registration checks against the completed service collection for this call.

This ordering matters because `GetMessageType()` discovers message types through registered handler contracts and caches its name lookup. Deferring new descriptors until after the first configured route lookup would make configuration depend on transport order.

A suitable implementation is to keep handler declaration records on the transport options and add a handler-registration phase before the existing configured steps in `Route66Builder.Finish()`. Apply the same phase to both code-only and configuration-backed transport overloads. Keep the existing public options constructors usable; they do not currently require an `IServiceCollection`.

The common DI package should own contract selection, implementation validation, and descriptor deduplication. Each transport continues to own its sources, topology, scheduler/receive-loop setup, and outgoing routes. No broker connection or handler resolution is needed to validate the registration model.

## Compatibility and migration

- Add in-process `Receive<T>()` and a receive builder. Retain `RegisterHandlersFor<T>()` and `RegisterHandlersFromAssembly(...)` with their current behavior; deprecation can be decided later.
- Add `WithHandler<T>()` to the existing broker receive builders before `From(...)`. This avoids changing Service Bus's public `void From(...)` return types or RabbitMQ's existing queue builder and `BoundTo` chain.
- Keep legacy assembly scanning route-only. Tests explicitly require a missing DI command handler to fail after scanning; silently turning that API into service discovery would change behavior. Automatic scanning, if desired later, needs an explicitly named API and assembly boundaries.
- Keep appsettings schemas intact. Configuration currently names messages and endpoints, not implementation types. Configuration-only users can keep manual DI; this first version does not infer implementations from wire names or add CLR type names to JSON.
- Preserve the Service Bus demo's appsettings branch when migrating its fluent branch. Move manual registrations into that branch or a shared explicit helper as appropriate; do not delete registrations that configuration-only startup still needs.
- Migrate fluent demos to the new receive/handler declarations and remove their redundant handler `AddTransient` calls. Keep application dependency registrations. Update transport and saga guides to distinguish services from routes.
- Preserve manual scoped/singleton/factory registrations and the per-dispatch scope behavior. Retain the legacy event behavior where a handler registered after `AddRoute66` is picked up at dispatch.

## Validation and acceptance criteria

Existing coverage to retain includes:

- In-process command/query/event registration tests, including duplicate handler rejection, repeated local route declaration, scoped handlers, events with no handlers, and handlers added after `AddRoute66`.
- `InProcessAssemblyScanTests`, especially the missing-DI-handler failure and leaving remote messages unrouted locally.
- Service Bus and RabbitMQ registration, receive, query, and configuration tests.
- Both `MixedTransportRoutingTests` suites: shared router behavior, independent routes, conflicting outgoing routes, and additive `AddRoute66` calls where currently covered.
- Saga registration/configuration/runtime tests, including the existing ordinary-handler conflict and the fixture that deliberately registers saga mappings after in-process routes.
- Core configuration tests for message-name lookup through handler contracts and named assemblies.

Add focused behavioral coverage during implementation:

1. For each transport, automatic registration supplies command, query, and event handlers without manual DI; the descriptors are transient and constructor dependencies resolve in the dispatch scope.
2. Missing and multiple command/query handlers still fail, including conflicts between automatic, manual, and saga registrations. Different implementations must never disappear through deduplication.
3. Multiple event handlers all run once per dispatch; repeating the same automatic contract/implementation pair adds no duplicate invocation. Pre-existing typed lifetimes are preserved.
4. A multi-message handler registers only the requested contract. Invalid handler/message pairs fail with useful errors, including a mismatched query result contract.
5. Transport-before-saga and saga-before-transport both work; events can invoke a saga and an ordinary handler; commands shared by two sagas fail when configured for handling.
6. Code/configuration combinations work in either callback order, including message types found only through newly registered handler contracts and prefixes set late in the callback.
7. Multiple `AddRoute66` calls remain additive, with the documented per-call validation boundary. Automatic registrations across calls do not introduce duplicate descriptors for the same pair.
8. Repeated declarations preserve existing route and receive-loop grouping behavior. Multiple handlers on one broker binding do not create extra receive loops.
9. Mixed transports preserve the selected outgoing routes and shared dispatch semantics. Receiving the same event type through two transports must not falsely promise handler isolation.
10. Existing-DI forms continue to support factories/custom lifetimes, and unfinished new handler declarations are diagnosed.
11. Fluent and appsettings demo startup paths still build; source compatibility of existing public receive builders and constructors is checked.

### Investigation results

On 31 October 2026, the targeted existing suites passed: **113 passed, 0 failed, 0 skipped** (in-process 20, Service Bus 38, RabbitMQ 22, core 8, sagas 25).

```bash
dotnet test src/Route66.sln --no-restore \
  --filter 'FullyQualifiedName~RegistrationTests|FullyQualifiedName~ConfigurationTests|FullyQualifiedName~MixedTransportRoutingTests|FullyQualifiedName~InProcessAssemblyScanTests|FullyQualifiedName~ServiceBusReceiveTests|FullyQualifiedName~RabbitMqReceiveTests|FullyQualifiedName~ServiceBusQueryTests|FullyQualifiedName~Sagas.Tests.SagaTests' \
  --verbosity minimal -m:1 -nr:false
```

The initial sandboxed invocation was blocked by MSBuild's local interprocess sockets; the successful invocation ran outside the sandbox. This was a selected test run, not the full suite or live broker/database integration testing. It validates the existing behavior used for this assessment; the new fluent receive tests cover the implemented API.

## Implementation

The shared registration phase now runs before configured message name lookup and before the existing handler checks. In-process exposes `Receive<T>().FromDependencyInjection()`. All three transports accept `WithHandler<THandler>()` on receive declarations and register that implementation as transient when the receive source is completed. Existing DI registrations and saga adapters still work through the forms without `WithHandler`.

The fluent demos and transport guides use the new API. The Service Bus appsettings demo keeps manual DI registration in its configuration branch because the JSON describes messages and endpoints without implementation types.

The final affected test run passed **128 tests, 0 failed, 0 skipped** across core, in-process, Service Bus, RabbitMQ, and sagas. It covers the new fluent receive tests and the existing registration, configuration, mixed routing, receive, and saga behavior. The full solution build, including the demos, completed with zero warnings and errors.

The implemented API keeps shared DI dispatch. Strict per-transport handler selection remains a separate design decision.
