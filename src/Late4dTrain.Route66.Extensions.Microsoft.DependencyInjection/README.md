# Register Route66 with Microsoft DI

`Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection` supplies `AddRoute66` and the builder shared by the transport and saga packages. Import `Late4dTrain.Route66.DependencyInjection` in the application. Each transport's DI package brings this project with it.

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
| [`UseInbox`](../Late4dTrain.Route66.Inbox/README.md) | Commit a delivery receipt with SQL Server, PostgreSQL or [MongoDB](../Late4dTrain.Route66.Inbox.MongoDb/README.md) writes and keep sends immediate |
| [`UseOutbox`](../Late4dTrain.Route66.Outbox/README.md) | Enlist ordinary command and event handlers in a transactional outbox with a scoped database session and hosted dispatcher |

Each `AddRoute66` call rechecks every registered command and query handler requirement before returning. Custom checks run only for their own call. Put interdependent registrations together. Multiple calls on the same service collection add to one registry, sharing `Source` and `MessageTypePrefix`. A second outgoing route for the same message kind and type fails. A broker receive can coexist with a separate outgoing route.

- `WithHandler<T>()` infers a closed handler contract. It registers a transient unless the same unkeyed service and implementation type already exist. If you registered an instance or factory, use `Receive<TMessage>()` without adding the handler again.
- For a scoped dependency or decorator, explicitly register the closed interface before `AddRoute66`, for example `services.AddScoped<ICommandHandler<PlaceOrder>, PlaceOrderHandler>()`. Registering the concrete class alone or an open generic fails the count check. Use unkeyed registrations because dispatch resolves unkeyed services.
- Each received command or query needs exactly one handler. Event subscribers share one scope per attempt and run in registration order. Handlers are shared across transports within the container. Registering one under a broker receive does not limit it to that broker.
- `IRoute66Router`, `ICommandRouter`, `IEventRouter` and `IQueryRouter` resolve to the same singleton. `HandlerRunner`, `MessageEnvelopeFactory` and `Route66Metrics` are singletons. A transport factory runs when the router is first resolved. Use the host or async disposal to release broker resources.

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

**Upgrading from ID-only detection** — The new cache namespace leaves old entries to expire. A redelivery during the transition can run again. A [custom store](../Late4dTrain.Route66.Core/README.md#broker-pipeline-and-extensions) receives an opaque 64-character key derived from the producer's source and ID.

Concurrent deliveries can both reach handlers before the cache write. Cache failures are logged and processing continues. Keep handlers idempotent. Saga state also tracks a separate bounded [history of handled IDs](../Late4dTrain.Route66.Sagas/README.md#duplicate-delivery).

Choose [`UseInbox`](../Late4dTrain.Route66.Inbox/README.md#settings-and-schema) for durable duplicate detection on Direct and broker deliveries. The `Inbox` section supplies cleanup and schema defaults. Select the store and optional `For<T>()` filters in code. An unavailable inbox fails the attempt. With `inbox.UseStore(instance)` the caller owns disposal. With `inbox.UseStore(factory)` DI owns the singleton the factory returns. If the same service collection uses [`UseOutbox`](../Late4dTrain.Route66.Outbox/README.md), specify disjoint incoming contracts on both registrations. The outbox already owns a receipt for its handlers.

Route66 resolves event subscribers in the attempt scope before opening an inbox transaction. An empty list or a list of saga adapters alone creates no ordinary receipt. Keep subscriber constructors free of side effects. For [events shared with sagas](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts), a committed receipt permits recovery of saved sends in saga registration order without repeating handler callbacks, decorators or key selection.

## Extend registration

A transport extension can use `Route66Builder.Services` and `Configuration`. Registration finishes in this order.

1. `WhenRegisteringHandlers` materialises fluent handler declarations.
2. `WhenConfigured` resolves configured names with `GetMessageType` and adds routes. Further configuration callbacks can be queued.
3. `AddRegistrationCheck` validates the final service collection. Use `HandlerRegistrationChecks` for command and query counts.

Use `AddCommandRoute`, `AddEventRoute` and `AddQueryRoute` for outgoing factories. Resolve singleton-safe dependencies from the provider passed to the factory. Broker extensions can use `GetEnvelopeFactoryFor` and `GetMessageTypesByName` to share wire naming. See the [Direct implementation](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/) and [Core tests](../Late4dTrain.Route66.Core.Tests/README.md).
