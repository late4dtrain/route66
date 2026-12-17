# Register Route66 with Microsoft DI

`Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection` supplies `AddRoute66` and the builder shared by the transport and feature packages. Import `Late4dTrain.Route66.DependencyInjection` in the application. Each transport's DI package brings this project with it.

## Wire an application

Put the [Core example](../Late4dTrain.Route66.Core/README.md#define-a-message-and-its-handler) in `Orders.cs` and the following in `Program.cs`. Use a .NET 10 console application with implicit usings, [Direct registration](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md) and `Microsoft.Extensions.DependencyInjection`. The example sends a command, handles the resulting event, then reads the projection with a query.

```csharp
using System.Collections.Concurrent;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton<ConcurrentDictionary<Guid, string>>();
services.AddRoute66(routes =>
{
    routes.UseDirect(direct =>
    {
        direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>();
        direct.Receive<OrderPlaced>().WithHandler<OrderProjection>();
        direct.Receive<GetOrderStatus>().WithHandler<GetOrderStatusHandler>();
    });
});

await using var provider = services.BuildServiceProvider(validateScopes: true);
var router = provider.GetRequiredService<IRoute66Router>();
var orderId = Guid.NewGuid();
await router.SendAsync(new PlaceOrder(orderId));
Console.WriteLine(await router.QueryAsync<GetOrderStatus, string>(new GetOrderStatus(orderId)));

public sealed class OrderProjection(ConcurrentDictionary<Guid, string> orders) : IEventHandler<OrderPlaced>
{
    public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken token)
    {
        orders[context.Message.OrderId] = "placed";
        return Task.CompletedTask;
    }
}

public sealed class GetOrderStatusHandler(ConcurrentDictionary<Guid, string> orders)
    : IQueryHandler<GetOrderStatus, string>
{
    public Task<string> HandleAsync(IQueryContext<GetOrderStatus> context, CancellationToken token)
        => Task.FromResult(orders.TryGetValue(context.Query.OrderId, out var status) ? status : "unknown");
}
```

The program prints `placed`. Direct awaits the event projection before the command returns. With separate broker consumers the projection can still be pending when a query runs. In ASP.NET Core register on `builder.Services` and inject the router from the host.

## Compose routes and handlers

| Registration | Role |
|---|---|
| [`UseDirect`](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md) | Call local handlers in the current process |
| [`UseAzureServiceBus`](../Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) | Send to queues and topics, receive from queues and subscriptions |
| [`UseRabbitMq`](../Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) | Send to queues and exchanges, consume from queues |
| [`UseSagas`](../Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md) | Register saga adapters, shared state and redelivery of pending messages |
| [`UseInbox`](../Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/README.md) | Commit a delivery receipt with SQL Server, PostgreSQL or [MongoDB](../Late4dTrain.Route66.Inbox.MongoDb/README.md) writes and keep sends immediate |
| [`UseOutbox`](../Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md) | Enlist ordinary command and event handlers in a transactional outbox with a scoped database session and hosted dispatcher |

Each `AddRoute66` call rechecks the required command and query handlers and selected singleton stores before returning. Custom checks run only for their own call. Put interdependent registrations together. Multiple calls on the same service collection add to one registry, sharing `Source` and `MessageTypePrefix`. A completed call snapshots naming, routes, retry policies and execution selections. A provider built before a later registration keeps its earlier settings, including when it first resolves the router afterwards. A second outgoing route for the same message kind and type fails. A broker receive can coexist with a separate outgoing route.

- Complete broker declarations with `From(...)` before the transport callback returns. Retained builders cannot modify the snapshot used for handler registration and receiver setup.
- `WithHandler<T>()` infers a closed handler contract. It registers a transient unless the same unkeyed service and implementation type already exist. If you registered an instance or factory, use `Receive<TMessage>()` without adding the handler again.
- For a scoped dependency or decorator, explicitly register the closed interface before `AddRoute66`, for example `services.AddScoped<ICommandHandler<PlaceOrder>, PlaceOrderHandler>()`. Registering the concrete class alone or an open generic fails the count check. Use unkeyed registrations because dispatch resolves unkeyed services.
- Each received command or query needs exactly one handler. Event subscribers share one scope per attempt and run in registration order. Handlers are shared across transports within the container. Registering one under a broker receive does not limit it to that broker.
- `IRoute66Router`, `ICommandRouter`, `IEventRouter` and `IQueryRouter` resolve to the same singleton. `HandlerRunner`, `MessageEnvelopeFactory` and `Route66Metrics` are singletons. A transport factory runs when the router is first resolved. Use the host or async disposal to release broker resources.

## Named event registration

Call `Receive<Placed>().Endpoint("board").WithHandler<Projection>().RequireHandler().From(...)` on a broker receiver. The group key is the exact endpoint name. Register an explicit factory with `WithHandler<Projection>(sp => new Projection(sp.GetRequiredService<Store>()))` or register `services.AddKeyedScoped<IEventHandler<Placed>, Projection>("board")` for an explicit lifetime. A keyed factory can also construct a decorator around another handler. Use only one registration for each intended callback. Configuration-only receive routes use `Endpoint` plus matching keyed DI registrations.

Use one physical receiver per independent copy. One receiver can accept multiple events under the same name. Every replica needs the same explicit `Source`, endpoint names and bindings. A name cannot cross queues, subscriptions or transports. Commands, queries and unnamed routes retain unkeyed resolution. A required event checks availability on the final provider without activating a handler. Registration order within the group is callback order.

Local policy selection starts with `routes.UseRecoverability<Placed>("board", configure)`, then `routes.UseRecoverability("board", configure)`, the application contract override and finally the application default. Transaction selection is exclusive. Select `options.For<Placed>("board")` or `options.ForEndpoint("board")` inside the chosen store registration. Overlapping transaction owners fail registration. Use [explicit saga membership](../Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#join-a-named-event-endpoint) for workflow callbacks.

Use `routes.ObserveEvent<Placed, ValidateOrder>("board")` for a scoped `IEventObserver<Placed>`. Its `BeforeAsync(context, token)` runs once inside each fresh group attempt before the first handler. It can validate business rules or record telemetry. It receives no continuation or settlement handle. Exceptions and cancellation use the handler policy. The observer does not change which handlers own independent transactions.

Custom receive adapters call `builder.RegisterEndpoint(name, types)` once per physical receiver, then pass `sp.GetEventEndpoint(name)` to the final `ReceivedMessageProcessor` constructor. Use the same logical name for the recovery binding. A manually constructed `EventEndpoint` still inherits the application-wide or type-specific transaction policy. Duplicate recovery runs only for participants keyed to that endpoint. The runtime derives the scoped identity from the trusted receiver and original producer tuple. See [event contracts](../Late4dTrain.Route66.Core/README.md#event-contracts-and-metadata) and the [broker demos](../../demo/README.md#one-event-two-independent-subscribers).

## Read settings and resolve message names

Pass `builder.Configuration.GetSection("Route66")` as the first argument to `AddRoute66` before the registration callback. The [configuration reference](../../README.md#configuration-appsettingsjson-and-environment-variables) lists the transport subsections and override rules.

| Setting | Code equivalent | Effect |
|---|---|---|
| `Source` | `routes.Source = new Uri("urn:orders:api")` | Identifies this application. Defaults to the entry assembly name. |
| `MessageTypePrefix` | `routes.MessageTypePrefix = "shop"` | Names `PlaceOrder` as `shop.place_order`. A `MessageType` attribute takes priority. |
| `MessageTypeAssemblies` | `routes.AddMessageTypesFrom(typeof(PlaceOrder).Assembly)` | Makes shared contracts available for routes named in configuration |
| `RememberHandledMessagesFor` | `routes.RememberHandledMessages(TimeSpan.FromHours(1))` | Enables a positive broker duplicate-detection window |
| `Recoverability` | `routes.UseRecoverability()` | Enables bounded retries for handlers with exponential backoff and jitter |

Configured routes use exact wire names. The builder searches registered handlers, the entry assembly and explicitly added assemblies. For unknown types, check the prefix and loaded assemblies. For ambiguous names, assign distinct `MessageType` attributes. Adding an assembly for name lookup does not register handlers.

### Configure retry policies

The [recoverability reference](../../README.md#handler-retries-and-recoverability) includes the JSON settings and transport outcomes. A `Recoverability` section enables the global policy automatically. In the same `AddRoute66` call, `UseRecoverability` can override individual settings. An environment setting such as `Route66__Recoverability__MaxRetries=2` allows up to three attempts.

```csharp
services.AddRoute66(routes =>
{
    routes.UseRecoverability(options => options.MaxRetries = 2);
    routes.UseRecoverability<PlaceOrder>(options =>
    {
        options.MaxRetries = 1;
        options.ShouldRetry = error => error is TimeoutException;
    });
    routes.UseRecoverability<OrderPlaced>(options => options.Enabled = false);
});
```

A typed policy starts from the built-in defaults and replaces the global policy for that contract. The last definition per contract wins across calls. Keep the predicate safe for concurrent use. Register a `TimeProvider` singleton to supply a clock for retry delays.

### Remember broker deliveries

Register an `IDistributedCache` for `RememberHandledMessages`. An in-memory cache covers one process. Replicas of a receiving application should share a cache and the same stable `Source`. Give each independent application a distinct `Source` so it has its own cache namespace.

For cached deliveries, Route66 remembers the producer's CloudEvents `source` and `id` together after all handlers succeed. Producers can reuse IDs independently. Messages without a source share the empty source. Direct dispatch, queries, deliveries protected by an inbox receipt and outbox events shared by ordinary and saga subscribers bypass cache reads and writes.

When only saga adapters handle a brokered command or event selected by `UseInbox` or `UseOutbox`, the configured cache remains active. A cache hit can recover pending sends for that delivery without running a saga step. Ordinary outbox handlers without saga subscribers retain the usual cache behavior.

A [custom store](../Late4dTrain.Route66.Core/README.md#broker-pipeline-and-extensions) receives an opaque 64-character key derived from the producer’s source and message ID. Store the full key so different producers can safely reuse the same ID.

Concurrent deliveries can both reach handlers before the cache write. Cache failures are logged and processing continues. Keep handlers idempotent. Saga state also tracks a separate bounded [history of handled IDs](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery).

### Register durable processing

[Reference the provider](../../README.md#installing) you use. For instance, `Late4dTrain.Route66.Inbox.SqlServer` includes Inbox registration, the runtime and SqlClient. For a custom or in-memory store, reference `Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection`. The [package table](../../README.md#packages) lists the equivalents for Outbox and Sagas.

Choose [`UseInbox`](../Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection/README.md) to commit a receipt and enlisted business writes while keeping sends immediate. Choose [`UseOutbox`](../Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md) to save outgoing messages as well. Only one policy may own a command or the whole event group. If using both features, make their `For<T>()` selections explicit and disjoint.

Select one store per feature. The caller owns a store supplied as an instance. DI owns the singleton returned by `UseStore<TStore>()` or `UseStore(sp => new MyStore(...))`. The provider's parameterless `Use…Store()` reads its feature's `Store` child. Pass an options callback to override bound values. Explicit connection strings, databases or factories use code settings for the store. See [store registration and configuration](../../README.md#store-registration-and-configuration).

Route66 resolves event subscribers in the attempt scope before opening an inbox transaction. An empty list or a list of saga adapters alone creates no ordinary receipt. Keep subscriber constructors free of side effects. For [events shared with sagas](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts), a committed receipt permits recovery of saved sends in saga registration order without repeating handler callbacks, decorators or key selection.

## Extend registration

A transport extension can use `Route66Builder.Services` and `Configuration`. Registration finishes in this order.

1. `WhenRegisteringHandlers` materialises fluent handler declarations.
2. `WhenConfigured` resolves configured names with `GetMessageType` and adds routes. Further configuration callbacks can be queued.
3. `AddRegistrationCheck` validates the service collection for this call. Use `RequireCommandHandler` and `RequireQueryHandler` to have Route66 recheck counts after each subsequent `AddRoute66`. Use `RequireSingleton(descriptor)` to retain exactly one unkeyed singleton for a service type across calls. Use `HandlerRegistrationChecks` for immediate checks.
4. Route66 freezes the configured policies and routes. Factories resolve their dependencies later from the actual provider.

Use `AddCommandRoute`, `AddEventRoute` and `AddQueryRoute` for outgoing factories. Resolve singleton-safe dependencies from the provider passed to the factory. Broker extensions can use `GetEnvelopeFactoryFor` and `GetMessageTypesByName` to share wire naming. See the [Direct implementation](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/) and [Core tests](../Late4dTrain.Route66.Core.Tests/README.md).

### Execution and persistence extensions

Register a [scoped policy and recovery participant](../Late4dTrain.Route66.Core/README.md#extending-execution) from the same `AddRoute66` callback. The application supplies the implementations.

```csharp
routes.AddExecutionPolicy<OrderPolicy>(new[] { typeof(PlaceOrder) });
routes.AddDuplicateRecovery<PlaceOrder, RetryCommittedNotifications>();
```

An empty contract list selects every ordinary command and event. The policy either invokes the complete group once and returns `ExecutionOutcome.Handled` after successful completion, or proves a previous commit and returns `ExecutionOutcome.Duplicate`. A probe must finish and release any resources before the serializer runs. Recovery receives the original identity without the message body. Multiple participants run sequentially in registration order. Keep local retry rules in `UseRecoverability`.

A custom provider can register an `IInboxStore` or `IOutboxStore` with `UseStore`. If the store exposes a database-specific session, the transaction implements that interface. Register a scoped proxy with `AddSession<TSession, TProxy>()` on the feature options. Resolve `IInboxSessionAccessor` or `IOutboxSessionAccessor` in the proxy constructor and call `GetRequired<TSession>()` only when a handler reads a session property. This allows constructor injection before reservation. Session access outside a transaction fails. See the [MongoDB Inbox proxy](../Late4dTrain.Route66.Inbox.MongoDb/IMongoDbInboxSession.cs) and [Outbox proxy](../Late4dTrain.Route66.Outbox.MongoDb/IMongoDbOutboxSession.cs).
