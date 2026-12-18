# Register sagas with Microsoft DI

Set `sagas.SendRetryPolicy` to opt into [bounded outgoing retries](../Late4dTrain.Route66.Sagas/README.md#quarantine-and-resume). Choose `.WhenMissing(...)` and `.RetainCompletion(...)` on each saga registration in code. The existing hosted worker also handles [durable deadlines and marker expiry](../Late4dTrain.Route66.Sagas/README.md#durable-deadlines-and-completion-markers). Resolve `SagaRecoveryOperations` for manual sweeps, inspection and conditional resume.

Set [`sagas.DeadlinePolicy`](../Late4dTrain.Route66.Sagas/README.md#recover-a-failed-deadline) in code to override the per-generation defaults. Configure the same policy across registrations and replicas. A custom store must implement `ISagaMaintenanceQuery` to support deadlines. The policy accepts 1 to 10,000 attempts, a retry delay from 1 millisecond to 365 days and a maximum retry age from that delay to 3,650 days. Lease duration ranges from 3 milliseconds to one day and execution timeout from 1 millisecond to one day.

Set `sagas.ReadLimits = new SagaReadLimits(pageSize: 50, maxPages: 4, maxRecords: 150, timeout: TimeSpan.FromSeconds(10))` in code to limit worker and operator reads. Each scan receives its own budget. Explicit limits require `ISagaPageQuery`. See [bounded scans and inspection](../Late4dTrain.Route66.Sagas/README.md#bounded-scans-and-inspection) for defaults and custom-store behavior.

`Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection` adds `UseSagas` to `AddRoute66`. It registers the state store, the message handlers that invoke each saga and a background service that retries unsent messages. Choose routes separately with [Direct](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md), [Azure Service Bus](../Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) or [RabbitMQ](../Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md).

For in-memory or custom stores, [reference](../../README.md#installing) `Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection`. Each durable saga provider includes this registration layer as a dependency.

Timestamp keys preserve tick precision by default. Use UTC `DateTime` values or `DateTimeOffset` values normalised to UTC by Route66. To enforce the same timestamp type on every lifecycle mapping, call `.UseKeyFormat(SagaKeyFormat.UtcDateTime)` or `.UseKeyFormat(SagaKeyFormat.DateTimeOffsetInstant)` on the result of `Add<TSaga, TState>()`. See [choosing a key format](../Late4dTrain.Route66.Sagas/README.md#choosing-a-key-format).

## Join a named event endpoint

Select a stable [broker endpoint](../Late4dTrain.Route66.Core/Receiving/EventEndpoint.cs) before the first role mapping. Configure the transport to deliver every mapped event type to that same endpoint. This example assumes the application has already configured its source, the `order-board` receiver and its saga store.

```csharp
routes.UseSagas(sagas =>
{
    sagas.Add<BoardWorkflow, BoardState>()
        .Named("board-orders")
        .Endpoint("order-board")
        .StartsWith<OrderPlaced>(m => m.OrderId)
        .ContinuesWith<Paid>(m => m.OrderId);
});
```

All roles for this workflow use the same endpoint. Its event adapters and duplicate recovery callbacks are keyed to that endpoint. Direct dispatch and unnamed receivers continue resolving the unkeyed registrations. Read the original producer, trusted endpoint and approved event attributes through `((IMessageMetadataContext)context).Metadata` from `Late4dTrain.Route66.Messaging`.

Choose a distinct saga definition and explicit storage name for each independent workflow. Existing records retain their source and endpoint ownership. Drain or reconcile outstanding work before changing either value. Two workflows cannot inherit one historical receipt. See [upgrading stored state](../Late4dTrain.Route66.Sagas/README.md#upgrade-stored-state) and [saved messages](../Late4dTrain.Route66.Sagas/README.md#upgrade-saved-messages-and-deadlines) for compatible deployment examples.

## Automatic completion and cancellation

Use `EndsWith` and `CancelsWith` when each message always ends the workflow. If a handler sometimes keeps the saga alive, use [a continuation with explicit Finish and Cancel calls](../Late4dTrain.Route66.Sagas/README.md#finish-or-cancel-from-a-handler) instead.

This console app registers two final events. One order is paid and another is abandoned. Reference this project, the Direct DI project and `Microsoft.Extensions.DependencyInjection`. Use a .NET 10 console project with implicit usings.

```csharp
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddRoute66(routes =>
{
    routes.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<CheckoutSaga, CheckoutState>()
            .Named("checkout")
            .StartsWith<OrderPlaced>(m => m.OrderId)
            .EndsWith<PaymentReceived>(m => m.OrderId)
            .CancelsWith<OrderAbandoned>(m => m.OrderId);
    });

    routes.UseDirect(direct =>
    {
        direct.Receive<OrderPlaced>();
        direct.Receive<PaymentReceived>();
        direct.Receive<OrderAbandoned>();
    });
});

await using var provider = services.BuildServiceProvider();
var events = provider.GetRequiredService<IEventRouter>();
var store = provider.GetRequiredService<ISagaStateStore>();
await events.PublishAsync(new OrderPlaced(1, 42m));
await events.PublishAsync(new OrderPlaced(2, 19m));
await events.PublishAsync(new PaymentReceived(1));
await events.PublishAsync(new OrderAbandoned(2));
Console.WriteLine(await store.FindAsync("checkout", "1") is null);
Console.WriteLine(await store.FindAsync("checkout", "2") is null);

public record OrderPlaced(int OrderId, decimal Total) : IEvent;
public record PaymentReceived(int OrderId) : IEvent;
public record OrderAbandoned(int OrderId) : IEvent;
public sealed class CheckoutState
{
    public decimal Total { get; set; }
}

public sealed class CheckoutSaga :
    IStartSagaHandler<CheckoutState, OrderPlaced>,
    IEndSagaHandler<CheckoutState, PaymentReceived>,
    ICancelSagaHandler<CheckoutState, OrderAbandoned>
{
    public Task HandleAsync(ISagaContext<CheckoutState, OrderPlaced> context, CancellationToken token)
    {
        context.State.Total = context.Message.Total;
        return Task.CompletedTask;
    }

    public Task HandleAsync(ISagaContext<CheckoutState, PaymentReceived> context, CancellationToken token)
    {
        Console.WriteLine($"Paid {context.State.Total}");
        return Task.CompletedTask;
    }

    public Task HandleAsync(ISagaContext<CheckoutState, OrderAbandoned> context, CancellationToken token)
    {
        Console.WriteLine($"Abandoned {context.State.Total}");
        return Task.CompletedTask;
    }
}
```

The program prints `Paid 42` and `Abandoned 19`, then `True` twice. Both terminal handlers can still use the loaded state. The runner applies the role after a successful return, including an early return. If a handler throws, its decision and buffered sends are discarded. A conflict can repeat the handler, including any console output.

## Registration rules

- Register each saga once with `Add<TSaga, TState>()`. The state must be a class with a public parameterless constructor. Give the saga a stable, unique `Named` value and use the same business key across all mappings. Otherwise the class's full name becomes the storage name.
- Map at least one start message. Multiple different start messages are allowed. A start can also reach an existing instance. Use `context.IsNew` to guard initialisation.
- Each mapped command or event must have exactly one matching lifecycle interface. An interface by itself creates no route. A second mapping for the same type, multiple applicable roles, a role mismatch or a query fails registration.
- `Add` uses `TryAddTransient` for the saga class. Each mapping adds a transient command or event adapter. A pre-existing registration of the class wins. Prefer transient sagas and keep workflow data in the state object.
- Declare incoming routes without `WithHandler<TSaga>()`. The adapter counts as the command's single handler. Events can also have ordinary subscribers or other sagas. Declare routes for every outgoing message as well.
- On a [shared event](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts), a committed ordinary inbox or outbox receipt skips all subscriber callbacks. Route66 can retry pending sends in saga registration order without invoking decorators, key selectors or lifecycle handlers. For contracts selected by `UseInbox` or `UseOutbox` and handled exclusively by saga adapters, a broker cache hit allows the same recovery.
- Put transports and `UseSagas` in one `AddRoute66` call. Their order in the callback is flexible. Missing store and missing start checks run as registration finishes.

## Store and hosting choices

All sagas in the container share one singleton `ISagaStateStore`. Choose it once. Additional `UseSagas` calls can add mappings and share the same worker. Repeated store selections and conflicting settings fail at registration.

| Choose | Use |
|---|---|
| Tests or a single disposable process | `UseInMemoryStore()` |
| Relational storage | [`UseSqlServerStore()`](../Late4dTrain.Route66.Sagas.SqlServer/README.md) or [`UsePostgreSqlStore()`](../Late4dTrain.Route66.Sagas.PostgreSql/README.md) |
| Document or table storage | [`UseMongoDbStore()`](../Late4dTrain.Route66.Sagas.MongoDb/README.md) or [`UseAzureTableStorageStore()`](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md) |
| Custom storage | `UseStore(instance)`, `UseStore<TStore>()` or `UseStore(sp => new MyStore(...))` implementing the [store contract](../Late4dTrain.Route66.Sagas/README.md#writing-a-store) |

Pass `configuration.GetSection("Route66")` to `AddRoute66` to read [saga settings](../Late4dTrain.Route66.Sagas/README.md#configuration). Choose the store and define the mappings in code. A call such as `sagas.UsePostgreSqlStore()` reads `Route66:Sagas:Store`. Supply `Route66__Sagas__Store__ConnectionString` privately. The options callback runs after binding. A supplied connection string, factory or MongoDB database uses code settings for the store. See [store registration and configuration](../../README.md#store-registration-and-configuration).

- `UseStore(instance)` leaves disposal to the caller. The generic and factory overloads register one singleton per provider. The provider disposes it. A null factory fails at registration and a null result fails at first resolution.
- Custom DI extensions can read `Route66SagaOptions.StoreConfiguration`, or use `BindStoreSettings(settings, ...)` to validate supported keys and bind the options. Apply overrides, validate, and capture a private snapshot before registering the store.
- `HandledMessageIdsToKeep` defaults to 100 and must be positive. It bounds duplicate recognition for each active record. Deleting a record removes that history.
- `UnsentMessageResendInterval` defaults to 30 seconds and must be between 1 and 4,294,967,294 milliseconds. The hosted service waits this long between sweeps and looks for messages older than that interval. Start the host for background delivery.
- Chain `.EnsureCreated()` on a store to register schema creation before the receiving services start. A custom store must implement `ISagaStoreSchema` for this. Without a running Generic Host, call `await provider.EnsureSagaStoreCreatedAsync()` for schema setup. Building a provider alone does not start the resender.

## Troubleshooting

If a step never runs, check its route, mapping and key. An unknown key on a non-start message logs `NoSagaRunning` (5004). If delivery fails after saving, look for `StepMessagesNotSent` (5006) and check the outgoing route and resender. Success (5002) and cancellation (5007) can leave a record with null state until pending messages have been sent. See [saga tests](../Late4dTrain.Route66.Sagas.Tests/README.md) for the corresponding scenarios.
