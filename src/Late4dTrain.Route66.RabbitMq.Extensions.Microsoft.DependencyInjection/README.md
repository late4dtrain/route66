# Register RabbitMQ with Microsoft DI

`Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` adds `UseRabbitMq` to `AddRoute66`. It includes the RabbitMQ transport and shared Route66 registration services.

## Subscribe to an event

This .NET worker uses `Microsoft.Extensions.Hosting`. Supply the broker URI privately under `ConnectionStrings:RabbitMq` (environment variable `ConnectionStrings__RabbitMq`). For development, the example uses `EnsureCreated()` to create the exchange, queue and binding at startup. The broker user must have permission to declare and bind these entities and consume from the queue.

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
var connection = builder.Configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:RabbitMq.");

builder.Services.AddRoute66(routes =>
{
    routes.MessageTypePrefix = "com.example.dinners";
    routes.UseRabbitMq(connection, broker =>
    {
        broker.Receive<DinnerIsReady>().WithHandler<BoardHandler>()
            .From("order-board-events").BoundTo("dinner-events", "dinner.ready");
    }).EnsureCreated();
});

await builder.Build().RunAsync();

public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

public sealed class BoardHandler : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Dinner {context.Message.DinnerId} is ready.");
        return Task.CompletedTask;
    }
}
```

Start the worker before publishing. In the publisher, use the same message contract and prefix, configure `broker.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready")` and inject `IEventRouter`. Each independently deployed subscriber needs its own bound queue. Replicas consuming the same queue share the deliveries.

## Registration and lifetime

Finish route declarations and set concurrency and timeout options inside `UseRabbitMq`. Route66 snapshots these values when that callback returns. Later edits to a retained options object do not change a provider's routes or provisioning. Keep a supplied serializer safe for concurrent use.

- `BoundTo` describes bindings for `EnsureCreated()`. If infrastructure already provisions the exchange, queue and binding, omit both calls. Keep `From("order-board-events")` to start consuming.
- For configuration-based routes, pass `builder.Configuration.GetSection("Route66")` to `AddRoute66` and call `routes.UseRabbitMq()`. Supply `Route66__RabbitMq__ConnectionString` privately. [See all settings](../Late4dTrain.Route66.RabbitMq/README.md#configuration).
- Use `Send<TCommand>().To(queue)` or `Query<TQuery>().To(queue)` for outbound work. Each outgoing message kind and type has one route across transports. Queries require a positive `QueryTimeout` (default 30 seconds) and use direct reply-to. Set `broker.QueryLimits` to bound the total wait and outstanding queries across the registration. See [query limits](../Late4dTrain.Route66.RabbitMq/README.md#query-limits).
- On untrusted receive routes, set `broker.StrictReplies = new() { DirectReplyTo = true }` or explicitly set `DenyAll = true`. See [reply permissions](../Late4dTrain.Route66.RabbitMq/README.md#restrict-query-replies) for equivalent configuration and public failure mapping.
- Received commands and queries require exactly one handler by the end of `AddRoute66`. Events allow zero or more. Chain `WithHandler` calls before `From` to register multiple event handlers.
- `MaxConcurrentMessages` sets consumer concurrency per queue. It defaults to 1. Optional `PrefetchCount` sets the unacknowledged delivery limit independently and otherwise follows concurrency. Registration rejects zero for either value.
- Set `broker.PublisherPool.Size` above zero to reuse confirmed channels. Set `broker.Capacity` to a `Late4dTrain.Route66.Capacity.BrokerCapacityOptions` instance to limit callers before serialization. Both sections are optional and snapshotted during registration. See [Capacity and pooling](../Late4dTrain.Route66.RabbitMq/README.md#capacity-and-pooling) for sizing, failure handling and explicit batching.
- `WithHandler` adds a transient service under the closed handler interface. A matching unkeyed typed registration keeps its lifetime. Omit `WithHandler` when DI already supplies the handler, including a saga adapter. Each attempt gets a fresh scope shared by all its event handlers.
- DI caches separate publishing and receiving connections per URI and one query channel per publishing connection by default. Each registration with `QueryLimits` has its own query channel. Factory, pooled or capacity-limited registrations each own separate clients. A hosted service starts and stops one consumer per queue on each broker and virtual host. Without a host, call `EnsureRabbitMqEntitiesCreatedAsync()` on the provider if you opted in, then start and stop the resolved `RabbitMqReceiveLoop` instances. Dispose the provider asynchronously.

### Configure a client factory

Pass a configured `RabbitMQ.Client.ConnectionFactory` when the URI alone cannot express the required TLS, recovery or client settings. Load the URI from the host's secret provider. Use a TLS-enabled broker URI and configure any required certificates before registering the factory.

```csharp
var factory = new RabbitMQ.Client.ConnectionFactory
{
    Uri = new Uri(connection),
    ClientProvidedName = "order-board",
    AutomaticRecoveryEnabled = true,
    NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
};
routes.UseRabbitMq(factory, broker =>
    broker.Receive<DinnerIsReady>().WithHandler<BoardHandler>().From("order-board-events"));
```

The application owns the factory and must keep it unchanged after registration. Route66 rejects a changed host, port or virtual host before opening a connection. Each factory registration has a separate cache per service provider, even when another registration uses the same factory. The provider owns the publishing connection, query channel and independent receiving connection. Supplying a factory preserves its client settings on both connections. Registration checks the same physical queue identity across URI and factory registrations. Ordinary consumption needs no queue declaration when the entities are already provisioned.

### Named subscribers

Set `Endpoint("order-board")` before `From` and add the event handlers with `WithHandler<T>()`, a scoped factory or keyed DI registrations using that exact name. Set an explicit application `Source`. For configuration, use the receive entry's `Endpoint` setting. Separate queues or subscriptions can consume the same event without sharing a callback group or receipt. See [named event subscribers](../Late4dTrain.Route66.RabbitMq/README.md#named-event-subscribers) and [stream ordering](../Late4dTrain.Route66.RabbitMq/README.md#ordering-a-stream).

### Durable retry

Use the [durable receiver example](../Late4dTrain.Route66.RabbitMq/README.md#durable-retry-and-dead-letter-import) to register a recovery store, a stable application source and `Receive<T>().DurableRetry(...).From(...)`. In configuration set `RecoveryEndpoint` on each command and event in the queue. Set `DeadLetterQueue` to an optional dedicated queue for manual import. Use identical settings on each receive entry for that endpoint. The container exposes one `RabbitMqDeadLetterImporter` per enabled import source. Resolve the collection by endpoint ID. Import never runs automatically.

## Protecting a projection

To update a PostgreSQL projection atomically with the incoming receipt, reference [`Late4dTrain.Route66.Inbox.PostgreSql`](../Late4dTrain.Route66.Inbox.PostgreSql/README.md). Add this selection inside the receiving application's `AddRoute66` callback.

```csharp
routes.UseInbox(inbox =>
{
    inbox.For<DinnerIsReady>();
    inbox.UsePostgreSqlStore(boardConnection);
});
```

Use the injected `IInboxSession` connection and transaction for the projection write. Console output and sends remain immediate. Provision the database schema separately, or chain `.EnsureCreated()` on `UsePostgreSqlStore` in development. The broker's `EnsureCreated()` provisions only the queue, exchange and binding. See [store configuration](../../README.md#store-registration-and-configuration).

## Troubleshooting

| Symptom | What to check |
|---|---|
| The host fails during startup | Check broker reachability and the virtual host. Without `EnsureCreated()`, the receiving queue must already exist. |
| Publishing succeeds but the handler never runs | Check the queue binding against the routing key. A publisher confirm is possible with no matching queue. |
| Registration reports that a queue already has a receiver | Combine all types received from that queue in one `UseRabbitMq` call. The check spans all `AddRoute66` calls on the same service collection and compares broker host, effective port, virtual host and case-sensitive queue name, regardless of credentials. |
| A message is rejected | Compare the sender's CloudEvents type and content type with the receiving route. Inspect `<queue>.dead-letter` for queues created by Route66. |
| A command or query is returned | Check that the target queue exists on the publisher's virtual host. Both operations use mandatory delivery. |

See the [RabbitMQ transport guide](../Late4dTrain.Route66.RabbitMq/README.md), the [RabbitMQ demo](../../demo/rabbitmq/README.md) and [Route66 registration](../../README.md#registration).
