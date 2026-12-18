# Register Azure Service Bus with Microsoft DI

`Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection` adds `UseAzureServiceBus` to `AddRoute66`. It brings in the Service Bus transport and shared Route66 registration services.

## Receive a command and publish an event

This .NET worker uses `Microsoft.Extensions.Hosting`. Supply a namespace connection string through your configuration provider under `ConnectionStrings:ServiceBus` (environment variable `ConnectionStrings__ServiceBus`). The worker needs Listen on the `make-dinner` queue and Send on the `dinner-events` topic. Provision both before starting it.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("ServiceBus")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:ServiceBus.");

builder.Services.AddRoute66(routes =>
{
    routes.MessageTypePrefix = "com.example.dinners";
    routes.UseAzureServiceBus(connection, bus =>
    {
        bus.Receive<MakeDinner>().WithHandler<KitchenHandler>().From("make-dinner");
        bus.Publish<DinnerIsReady>().To("dinner-events");
    });
});

await builder.Build().RunAsync();

public sealed record MakeDinner(Guid DinnerId) : ICommand;
public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

public sealed class KitchenHandler : ICommandHandler<MakeDinner>
{
    public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken)
        => context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
}
```

In the sending application, use the same contracts and prefix, configure `bus.Send<MakeDinner>().To("make-dinner")`, and inject `ICommandRouter`. A subscriber uses `bus.Receive<DinnerIsReady>().WithHandler<BoardHandler>().From("dinner-events", "order-board")`. Give independent subscribers different subscription names. Replicas of one service can share a subscription.

## Registration and lifetime

Finish route declarations and set concurrency and timeout options inside `UseAzureServiceBus`. Route66 snapshots these values when that callback returns. Later edits to a retained options object do not change a provider's routes or provisioning. Keep a supplied serializer safe for concurrent use.

- For development, append `.EnsureCreated()` to the `UseAzureServiceBus(…)` call. It needs Manage permission and creates missing entities for that call at host startup. Add a subscription receive route in the subscriber to include its subscription.
- `UseAzureServiceBus()` reads `Route66:AzureServiceBus` when `AddRoute66` receives `builder.Configuration.GetSection("Route66")`. Set `Route66__AzureServiceBus__ConnectionString` privately for this overload. To use another namespace, pass a separate configuration section. [See all settings](../Late4dTrain.Route66.AzureServiceBus/README.md#configuration).
- Each outgoing message kind and type has one route across transports. A receive declaration is independent. Each received command or query needs exactly one handler by the end of `AddRoute66`. Events allow zero or more. Chain `WithHandler` calls before `From` for event fan-out.
- `WithHandler` registers a transient handler under its closed interface. It preserves a matching unkeyed typed registration. Omit it when DI already supplies the handler, including a saga adapter. Each attempt gets a fresh scope shared by all its event handlers.
- DI caches a client per connection string. A hosted service starts and stops one processor per queue or topic subscription in each namespace. `MaxConcurrentMessages` defaults to 1 per processor. When running without a host, call `EnsureServiceBusEntitiesCreatedAsync()` on the provider if you opted in to creation, then start and stop the resolved `ServiceBusReceiveLoop` instances. Dispose the provider asynchronously.

### Capacity settings

Set `bus.QueryLimits` for an optional end-to-end timeout and a limit on outstanding queries. These limits apply across query routes in the registration and use a separate answer session. See [query limits](../Late4dTrain.Route66.AzureServiceBus/README.md#query-limits).

On untrusted receive routes, set `bus.StrictReplies = new() { Queues = new[] { "kitchen-answers" } }` or explicitly set `DenyAll = true`. See [reply permissions](../Late4dTrain.Route66.AzureServiceBus/README.md#restrict-query-replies) for equivalent configuration and public failure mapping.

The following example limits each sending destination in one `UseAzureServiceBus` registration. Import `Late4dTrain.Route66.Capacity` for `BrokerCapacityOptions`. Adjust one setting at a time against a measured workload.

```csharp
bus.MaxConcurrentMessages = 4;
bus.PrefetchCount = 8;
bus.Capacity = new BrokerCapacityOptions
{
    MaxInFlight = 8,
    QueueLimit = 16,
    AdmissionTimeout = TimeSpan.FromSeconds(1),
    RatePerSecond = 100,
    Burst = 50
};
```

Configuration accepts the same property names under `AzureServiceBus`, including a nested `Capacity` object. Route66 validates and snapshots these settings during registration. Omit `Capacity` to disable admission limits and leave `PrefetchCount` at zero to disable prefetch. DI disposes destination gates with the provider. When constructing transports directly, share a caller-owned `DestinationGate` for each destination and dispose it after the senders stop. See [capacity and prefetch](../Late4dTrain.Route66.AzureServiceBus/README.md#capacity-and-prefetch) and [explicit batches](../Late4dTrain.Route66.AzureServiceBus/README.md#explicit-batches) for lock budgets and partial delivery.

### Managed identity and client settings

Install `Azure.Identity` in the host. Pass the namespace host without a URI scheme or path. This example assumes the application already has permission to receive from the provisioned queue and send to the topic.

```csharp
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddSingleton<TokenCredential>(_ =>
    new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
builder.Services.AddRoute66(routes =>
{
    routes.UseAzureServiceBus("kitchen.servicebus.windows.net",
        sp => sp.GetRequiredService<TokenCredential>(), bus =>
        {
            bus.ConfigureClient = client => client.TransportType = ServiceBusTransportType.AmqpWebSockets;
            bus.Receive<MakeDinner>().WithHandler<KitchenHandler>().From("make-dinner");
            bus.Publish<DinnerIsReady>().To("dinner-events");
        });
});
```

You can also pass an existing `TokenCredential` directly. The application owns supplied credentials. A credential factory runs on initial client construction for each provider and should resolve singleton dependencies. Every credential or custom client-options registration gets its own client, senders and answer sessions. A duplicate receive path on the same namespace fails registration even when authentication modes differ.

Omit provisioning for ordinary delivery. If the host must create entities under token authentication, explicitly call `.EnsureCreated(administrationCredential)` or `.EnsureCreated(sp => ...)` with a management credential. The plain `.EnsureCreated()` overload remains available for connection-string registrations. Data client settings do not configure the administration client.

### Named subscribers

Set `Endpoint("order-board")` before `From` and add the event handlers with `WithHandler<T>()`, a scoped factory or keyed DI registrations using that exact name. Set an explicit application `Source`. For configuration, use the receive entry's `Endpoint` setting. Separate queues or subscriptions can consume the same event without sharing a callback group or receipt. See [named event subscribers](../Late4dTrain.Route66.AzureServiceBus/README.md#named-event-subscribers) and [event sessions](../Late4dTrain.Route66.AzureServiceBus/README.md#event-sessions).

### Durable retry

Use the [durable receiver example](../Late4dTrain.Route66.AzureServiceBus/README.md#durable-retry-and-dead-letter-import) to register a recovery store, a stable application source and `Receive<T>().DurableRetry(...).From(...)`. In configuration set `RecoveryEndpoint` on each command and event in the queue or subscription. Set `ImportDeadLetters` to `true` for manual import from the native dead-letter subqueue. Use identical settings on each receive entry for that endpoint. The container exposes one `ServiceBusDeadLetterImporter` per enabled import source. Resolve the collection by endpoint ID. Import never runs automatically.

## Protecting handler writes

To buffer `DinnerIsReady` with database changes, reference [`Late4dTrain.Route66.Outbox.SqlServer`](../Late4dTrain.Route66.Outbox.SqlServer/README.md). Add a store in the receiving application's `AddRoute66` callback. Supply the database connection separately from Service Bus credentials.

```csharp
routes.UseOutbox(outbox =>
{
    outbox.For<MakeDinner>();
    outbox.UseSqlServerStore(ordersConnection);
});
```

Provision the database schema separately. For development, chain `.EnsureCreated()` on `UseSqlServerStore`. Service Bus provisioning covers broker entities only. Use the injected `IOutboxSession` connection and transaction for participating database writes. `PublishAsync` buffers the event until commit. The worker can retry pending sends after the input message has been completed. [Store settings](../../README.md#store-registration-and-configuration) apply across transports.

## Troubleshooting

| Symptom | What to check |
|---|---|
| Registration reports a missing source | Finish each `Receive<T>().WithHandler<H>()` chain with `From(queue)` or `From(topic, subscription)`. |
| Registration reports that an entity already has a receiver | Combine all types received from that queue or topic subscription in one `UseAzureServiceBus` call. In one namespace the check ignores entity-name casing and credentials and spans all `AddRoute66` calls on the same service collection. |
| No messages arrive | Start the host. Check Listen permission and the subscription's type filters. |
| Dead-letter reason `Route66.Rejected` | Read the description. Compare the sender's CloudEvents type and serializer with the receiving route. |
| A query times out | Receive queries from a queue. The asker needs a session-enabled `AnswerQueue` in the same namespace and a positive `QueryTimeout` (default 30 seconds). Check that the answerer can send to that queue. |

See [Service Bus delivery, scheduling and queries](../Late4dTrain.Route66.AzureServiceBus/README.md), the [Service Bus demo](../../demo/servicebus/README.md) and [Route66 registration](../../README.md#registration).
