# Register Direct with Microsoft DI

`Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection` adds `UseDirect` to `AddRoute66`. Use it to run handlers in the caller's process. It includes the Direct transport and the shared Route66 registration package.

## Dispatch a command

This console example uses the default .NET service provider. Reference `Microsoft.Extensions.DependencyInjection` as well if your application does not already supply it. In ASP.NET Core or a Generic Host, register on `builder.Services` and inject `ICommandRouter` from the host.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddRoute66(routes => routes.UseDirect(direct =>
{
    direct.Receive<PrintTicket>().WithHandler<PrintTicketHandler>();
}));

await using var provider = services.BuildServiceProvider(validateScopes: true);
var commands = provider.GetRequiredService<ICommandRouter>();
await commands.SendAsync(new PrintTicket(42));

public sealed record PrintTicket(int Table) : ICommand;

public sealed class PrintTicketHandler : ICommandHandler<PrintTicket>
{
    public Task HandleAsync(IMessageContext<PrintTicket> context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Table {context.Message.Table}");
        return Task.CompletedTask;
    }
}
```

The call prints `Table 42` before it returns. A handler exception reaches the caller. No background service or broker is required.

## Which declaration to use

| Goal | Registration |
|---|---|
| Select local routes and register a handler | `Receive<T>().WithHandler<THandler>()`. Chain another `WithHandler` for a second event handler. |
| Use a handler already in DI or a saga adapter | `Receive<T>()` selects all the message's supported kinds. |
| Select one local route kind with handlers registered separately | `Send<TCommand>()`, `Publish<TEvent>()` or `Query<TQuery>()`. A query must implement `IQuery<TResult>`. |
| Show which messages will be scheduled | `ScheduleSend<TCommand>()` and `SchedulePublish<TEvent>()` share the corresponding immediate routes. |

With `services.AddRoute66(configuration.GetSection("Route66"), routes => routes.UseDirect())`, list CloudEvents type names in `Route66:Direct:MessageTypes`. Configuration supplies routes. Register handlers in code.

## Adding a durable receipt

For a database-backed handler, reference the chosen [provider](../../README.md#packages). For example, `Late4dTrain.Route66.Inbox.SqlServer` brings the Inbox registration layer. Inside the same `AddRoute66` callback, alongside `UseDirect`, add the following to protect the `PrintTicket` delivery.

```csharp
routes.UseInbox(inbox =>
{
    inbox.For<PrintTicket>();
    inbox.UseSqlServerStore(connectionString);
});
```

Provision the schema separately or chain `.EnsureCreated()` in development. The example's console output is an external effect and can repeat after failure. For atomic database writes, inject `IInboxSession` and use its connection and transaction. Direct assigns a new ID on each ordinary send. Retrying an application request with a new ID still needs a business idempotency key.

## Lifetimes and troubleshooting

- `WithHandler` adds a transient service for the closed handler interface. An existing unkeyed registration of the same interface and implementation type keeps its lifetime. To use a scoped handler, register it with `services.AddScoped<ICommandHandler<PrintTicket>, PrintTicketHandler>()` and use `Receive<PrintTicket>()`.
- Each dispatch attempt creates a fresh scope. All handlers of one event share that scope and run sequentially. The router and in-memory scheduler are singletons. Disposing the provider drops pending schedules and waits for running scheduled handlers.
- **Missing or multiple handlers** — By the end of `AddRoute66`, each routed command or query needs exactly one registration for its handler interface. Registering only the concrete class will fail. Events can have zero or more handlers.
- **Multiple routes** — Repeated declarations for the same kind and type coalesce inside one `UseDirect` block. Check other blocks and broker sends for a competing route.
- **A scheduled handler failed** — Check log event 2003, `ScheduledMessageFailed`. Scheduling returns before the handler runs.

See the [Direct transport guide](../Late4dTrain.Route66.Direct/README.md) for scheduling and cancellation, the [Direct demo](../../demo/direct/README.md) for a working application, and [Route66 registration](../../README.md#registration) for shared settings.
