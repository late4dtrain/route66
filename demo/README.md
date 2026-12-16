# Route66 demos

All four demos take restaurant orders over HTTP. Start with Direct to see one process handle an order from start to finish. Then compare how the same delayed message behaves on each broker, or run Mixed to see a saga wait for events from two services.

| Demo | What to try | Projects | Additional requirements |
|---|---|---|---|
| [Direct](direct/README.md) · 5066 | Cancel a scheduled serve, inspect the active saga, then serve the dinner to finish automatically | [API](direct/Route66.Demo.Direct/README.md) | None |
| [Azure Service Bus](servicebus/README.md) · 5067 | Withdraw a scheduled chase and compare fluent registration to configuration | [API](servicebus/Route66.Demo.ServiceBus.Api/README.md), [Kitchen](servicebus/Route66.Demo.ServiceBus.Kitchen/README.md), [Contracts](servicebus/Route66.Demo.ServiceBus.Contracts/README.md) | Service Bus namespace with topics |
| [RabbitMQ](rabbitmq/README.md) · 5068 | Follow a scheduled event to two quorum queues and see why a chase still arrives after a cancellation attempt | [API](rabbitmq/Route66.Demo.RabbitMq.Api/README.md), [Kitchen](rabbitmq/Route66.Demo.RabbitMq.Kitchen/README.md), [Contracts](rabbitmq/Route66.Demo.RabbitMq.Contracts/README.md) | Docker Compose for RabbitMQ 4.4 |
| [Mixed](mixed/README.md) · 5069 | Query both workers and watch a saga call `Finish()` when both are ready | [API](mixed/Route66.Demo.Mixed.Api/README.md), [Kitchen](mixed/Route66.Demo.Mixed.Kitchen/README.md), [Bar](mixed/Route66.Demo.Mixed.Bar/README.md), [Contracts](mixed/Route66.Demo.Mixed.Contracts/README.md) | Both brokers |

## First run

Install the .NET 10 SDK and run the commands from the repository root. For example, start Direct in one terminal.

```sh
dotnet run --project demo/direct/Route66.Demo.Direct
```

Send requests using the API's `.http` file in Visual Studio, Rider or VS Code's REST Client. Each guide also has a Bash walkthrough using `curl` and `jq`. For PowerShell, try this in a second terminal.

```powershell
$api = "http://localhost:5066"
$order = Invoke-RestMethod -Method Post -Uri "$api/dinners" -ContentType "application/json" -Body '{"dish":"Risotto","guests":2}'
$dinner = "$api/dinners/$($order.dinnerId)"
Invoke-RestMethod "$dinner/saga"
Invoke-RestMethod -Method Post -Uri "$dinner/serve?inSeconds=5"
Start-Sleep -Seconds 6
Invoke-RestMethod $dinner
```

Look for `served` on the board. The saga endpoint now returns 404. Stop the host with Ctrl+C. The demos keep their boards, saga state and duplicate detection caches in memory. Restarting a process resets its local data even if a broker still holds messages.

## Following a request

Each API returns the caller's `X-Correlation-Id` header or generates a new one. Search for that value in the handler logs across processes. The order ID identifies the business record across separate requests. Each request starts its own conversation unless you supply the same header again.

Controllers inject `ICommandRouter`, `IQueryRouter` or `IEventRouter` as needed. The projects reference the libraries in [src](../src) directly. See the [main guide](../README.md) for package installation and the [Direct](../src/Late4dTrain.Route66.Direct/README.md), [Azure Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/README.md), [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/README.md) and [saga](../src/Late4dTrain.Route66.Sagas/README.md) guides for the underlying APIs.
