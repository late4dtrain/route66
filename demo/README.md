# Route66 demos

All four demos take restaurant orders over HTTP. Start with Direct to see one process handle an order from start to finish. Then compare how the same delayed message behaves on each broker, or run Mixed to see a saga wait for events from two services.

| Demo | What to try | Projects | Additional requirements |
|---|---|---|---|
| [Direct](direct/README.md) · 5066 | Cancel a scheduled serve, inspect the active saga, then serve the dinner to finish automatically | [API](direct/Route66.Demo.Direct/README.md) | None |
| [Azure Service Bus](servicebus/README.md) · 5067 | Withdraw a scheduled chase and compare fluent registration to configuration | [API](servicebus/Route66.Demo.ServiceBus.Api/README.md), [Kitchen](servicebus/Route66.Demo.ServiceBus.Kitchen/README.md), [Contracts](servicebus/Route66.Demo.ServiceBus.Contracts/README.md) | Service Bus namespace with topics |
| [RabbitMQ](rabbitmq/README.md) · 5068 | Follow a scheduled event to three quorum queues and see why a chase still arrives after a cancellation attempt | [API](rabbitmq/Route66.Demo.RabbitMq.Api/README.md), [Kitchen](rabbitmq/Route66.Demo.RabbitMq.Kitchen/README.md), [Contracts](rabbitmq/Route66.Demo.RabbitMq.Contracts/README.md) | Docker Compose for RabbitMQ 4.4 |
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

## One event, two independent subscribers

Both broker APIs give the same `DinnerIsReady` event to two handlers in the same process. Each has its own broker copy, inbox receipt and recovery record. The kitchen also receives a copy on its original route.

| Logical endpoint | RabbitMQ queue | Service Bus subscription | Effect on `GET /dinners/{id}` |
| --- | --- | --- | --- |
| `order-board` | `api-dinner-events` | `api` | Sets `status` to `ready` and advances `boardVersion` |
| `notifications` | `api-dinner-notifications` | `api-notifications` | Logs a notification and sets `notified` to `true` |

To observe a transient failure, start the [RabbitMQ kitchen](rabbitmq/README.md#running-it) or [Service Bus kitchen](servicebus/README.md#running-it). Before launching its API, set `Demo__FailBoardOnce=true` in the API terminal. Use `export Demo__FailBoardOnce=true` in Bash or `$env:Demo__FailBoardOnce = "true"` in PowerShell. Submit an order after both hosts have started.

1. The kitchen schedules the event five seconds ahead. Check the order every second. The first board write fails once per API process. Notifications can complete while the board is still `ordered`.
2. About five seconds later the recovery worker calls the board handler again. Both handler logs show the same message ID. The final response has `status: "ready"`, `boardVersion: 1` and `notified: true`.
3. Submit another order to see the usual path. Remove the environment setting before starting a fresh demo.

For a validation check, post `{"dish":" ","guests":2}` to `/dinners`. Both broker APIs return HTTP 400 before creating an order or sending a command. The two subscribers also reject events with a blank dish.

The kitchen uses the dinner ID as the stream key. The API accepts the current wire name and its `.v1` alias. Older payloads without `Version` start at 1. The board skips stale versions and defers a gap through [recovery](../src/Late4dTrain.Route66.Recovery/README.md). The HTTP sample publishes only the first version. The [database tests](../src/Late4dTrain.Route66.Inbox.Tests/Fixtures/OrderedProjectionFixture.cs) exercise versions 1, 3, 2 and 2 again across replicas.

**Use disposable demo resources.** The APIs use an in-memory inbox and explicitly allow a volatile handoff with `UseInMemoryStoreForTests()`. Stopping the process loses pending retries, receipts and board state, including work the broker has already acknowledged. Run a single API instance. For production use a durable recovery store and [enlist the projection write](../src/Late4dTrain.Route66.Inbox/README.md#apply-versions-in-order) in the receipt transaction.

## Following a request

Each API returns the caller's `X-Correlation-Id` header or generates a new one. Search for that value in the handler logs across processes. The order ID identifies the business record across separate requests. Each request starts its own conversation unless you supply the same header again.

Controllers inject `ICommandRouter`, `IQueryRouter` or `IEventRouter` as needed. The projects reference the libraries in [src](../src) directly. See the [main guide](../README.md) for package installation and the [Direct](../src/Late4dTrain.Route66.Direct/README.md), [Azure Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/README.md), [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/README.md) and [saga](../src/Late4dTrain.Route66.Sagas/README.md) guides for the underlying APIs.
