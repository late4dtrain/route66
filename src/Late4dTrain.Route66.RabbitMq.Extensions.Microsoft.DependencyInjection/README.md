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

- `BoundTo` describes bindings for `EnsureCreated()`. If infrastructure already provisions the exchange, queue and binding, omit both calls. Keep `From("order-board-events")` to start consuming.
- For configuration-based routes, pass `builder.Configuration.GetSection("Route66")` to `AddRoute66` and call `routes.UseRabbitMq()`. Supply `Route66__RabbitMq__ConnectionString` privately. [See all settings](../Late4dTrain.Route66.RabbitMq/README.md#configuration).
- Use `Send<TCommand>().To(queue)` or `Query<TQuery>().To(queue)` for outbound work. Each outgoing message kind and type has one route across transports. Queries require a positive `QueryTimeout` (default 30 seconds) and use direct reply-to.
- Received commands and queries require exactly one handler by the end of `AddRoute66`. Events allow zero or more. Chain `WithHandler` calls before `From` to register multiple event handlers.
- `MaxConcurrentMessages` sets consumer concurrency and prefetch per queue. It defaults to 1. Registration rejects zero in both code and configuration.
- `WithHandler` adds a transient service under the closed handler interface. A matching unkeyed typed registration keeps its lifetime. Omit `WithHandler` when DI already supplies the handler, including a saga adapter. Each delivery gets its own scope shared by all its event handlers.
- DI caches separate publishing and receiving connections per URI and one query channel per URI. A hosted service starts and stops one consumer per queue on each broker and virtual host. Without a host, call `EnsureRabbitMqEntitiesCreatedAsync()` on the provider if you opted in, then start and stop the resolved `RabbitMqReceiveLoop` instances. Dispose the provider asynchronously.

## Troubleshooting

| Symptom | What to check |
|---|---|
| The host fails during startup | Check broker reachability and the virtual host. Without `EnsureCreated()`, the receiving queue must already exist. |
| Publishing succeeds but the handler never runs | Check the queue binding against the routing key. A publisher confirm is possible with no matching queue. |
| Registration reports that a queue already has a receiver | Combine all types received from that queue in one `UseRabbitMq` call. The check spans all `AddRoute66` calls on the same service collection and compares broker host, effective port, virtual host and case-sensitive queue name, regardless of credentials. |
| A message is rejected | Compare the sender's CloudEvents type and content type with the receiving route. Inspect `<queue>.dead-letter` for queues created by Route66. |
| A command or query is returned | Check that the target queue exists on the publisher's virtual host. Both operations use mandatory delivery. |

See the [RabbitMQ transport guide](../Late4dTrain.Route66.RabbitMq/README.md), the [RabbitMQ demo](../../demo/rabbitmq/README.md) and [Route66 registration](../../README.md#registration).
