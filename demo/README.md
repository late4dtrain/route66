# Route66 demos

Three runnable demos of the same restaurant, one for each transport. Each one takes orders over HTTP and sends them as messages; the console logs show where each message goes.

| Demo | Shows | Projects | Needs |
|---|---|---|---|
| [inprocess](inprocess/README.md) | Commands, a query, an event with two handlers, scheduling and cancelling, and a saga, all in one process | One minimal API | The .NET 10 SDK |
| [servicebus](servicebus/README.md) | Commands to queues, an event to a topic with two subscriptions, scheduling and cancelling on Service Bus, `EnsureCreated`, duplicate skipping, and everything configured in `appsettings.json` | An API that sends, a kitchen that handles, and their shared messages | An Azure Service Bus namespace, Standard tier |
| [rabbitmq](rabbitmq/README.md) | The same over RabbitMQ: commands to queues, an event to an exchange with two bound queues, delayed delivery on quorum queues, and `EnsureCreated`, configured in code | The same three projects | Docker, for RabbitMQ 4.4 |

**What all three show:**
- **Correlation:** every request joins a conversation, the caller's `X-Correlation-Id` header or a new one. Every message it leads to carries that ID, across processes and brokers. So does every log written while handling those messages, through Route66's logging scope.
- **Trying it out:** each API comes with an `.http` file of requests, for Visual Studio, Rider or VS Code's REST Client, and its README has the same steps with `curl`.
- **Reading the logs:** the consoles show each log's scope on its line, so you can follow a dinner through every handler by its `CorrelationId`.

**References:** the demos use the libraries as projects in this repository, so they always run the code here. An application of your own would reference the `Late4dTrain.Route66.*` packages instead.

**`IRouter` in ASP.NET Core:** ASP.NET Core has an `IRouter` of its own (`Microsoft.AspNetCore.Routing.IRouter`) that web projects import implicitly. The demos inject the narrower `ICommandRouter`, `IQueryRouter` and `IEventRouter` instead. Alternatively, use the full name, or a `using` alias.
