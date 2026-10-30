# Route66 demos

Four runnable demos of the same restaurant: one for each transport, and one that uses all three at once. Each one takes orders over HTTP and sends them as messages; the console logs show where each message goes.

| Demo | Shows | Projects | Needs |
|---|---|---|---|
| [inprocess](inprocess/README.md) | Commands, a query, an event with two handlers, scheduling and cancelling, and a saga, all in one process | One minimal API | The .NET 10 SDK |
| [servicebus](servicebus/README.md) | Commands to queues, an event to a topic with two subscriptions, scheduling and cancelling on Service Bus, `EnsureCreated` and duplicate skipping, set up in code, with the same setup in `appsettings.json` as an example | An API that sends, a kitchen that handles, and their shared messages | An Azure Service Bus namespace, Standard tier |
| [rabbitmq](rabbitmq/README.md) | The same over RabbitMQ: commands to queues, an event to an exchange with two bound queues, delayed delivery on quorum queues, and `EnsureCreated` | The same three projects | Docker, for RabbitMQ 4.4 |
| [mixed](mixed/README.md) | All three transports in one application: in-process commands, events and a query; commands, events and queries over Service Bus and over RabbitMQ, with their answers coming back; and a saga whose messages travel all three ways | An API on all three, a kitchen on Service Bus, a bar on RabbitMQ, and their shared messages | Docker, and a Service Bus namespace |

**What they all show:**
- **Correlation:** every request joins a conversation, the caller's `X-Correlation-Id` header or a new one. Every message it leads to carries that ID, across processes and brokers. So does every log written while handling those messages, through Route66's logging scope.
- **Trying it out:** each API comes with an `.http` file of requests, for Visual Studio, Rider or VS Code's REST Client, and its README has the same steps with `curl`.
- **Reading the logs:** the consoles show each log's scope on its line, so you can follow a dinner through every handler by its `CorrelationId`.

**References:** the demos use the libraries as projects in this repository, so they always run the code here. An application of your own would reference the `Late4dTrain.Route66.*` packages instead.

**Routers:** each endpoint injects the router for what it does: `ICommandRouter`, `IQueryRouter` or `IEventRouter`. `IRoute66Router` combines all three.

**The guides:** the demos show the shapes; the [main README](../README.md) explains them, and each transport has its own guide — [InProcess](../src/Late4dTrain.Route66.InProcess/README.md), [Azure Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/README.md), [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/README.md) and [sagas](../src/Late4dTrain.Route66.Sagas/README.md).
