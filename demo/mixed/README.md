# Mixed demo

The [front-of-house API](Route66.Demo.Mixed.Api/README.md) takes orders over HTTP, updates a board through Direct and uses a saga to serve dinner and drinks together. The [kitchen](Route66.Demo.Mixed.Kitchen/README.md) takes dinner orders and answers stock queries over Azure Service Bus. The [bar](Route66.Demo.Mixed.Bar/README.md) takes drink orders and answers queries about its tally over RabbitMQ.

All three hosts reference the [broker contracts](Route66.Demo.Mixed.Contracts/README.md). The API keeps its [Direct messages](Route66.Demo.Mixed.Api/Orders.cs) local.

```mermaid
sequenceDiagram
    actor Guest
    participant API as Front of house API
    participant Router as API router
    participant Take as TakeOrderHandler
    participant Query as GetOrderHandler
    participant Saga as TableSaga
    participant RMQ as RabbitMQ
    participant Bar
    participant SB as Azure Service Bus
    participant Kitchen
    participant Board as OrderBoardProjection

    Guest->>API: POST /orders
    API->>Router: Send TakeOrder
    Router->>Take: TakeOrder
    Take->>Router: Publish OrderTaken
    Router-->>Board: OrderTaken
    Router-->>Saga: OrderTaken (starts saga)
    Saga->>Saga: Save the order with both outgoing commands
    Saga->>RMQ: Send OrderDrinks to bar-orders
    Saga->>SB: Send OrderDinner to kitchen-orders
    par Prepare drinks
        RMQ->>Bar: Deliver OrderDrinks
        Bar->>RMQ: Schedule DrinksAreReady (2 s)
        RMQ-->>Router: DrinksAreReady via bar-events
        Router-->>Board: DrinksAreReady
        Router-->>Saga: DrinksAreReady
    and Prepare dinner
        SB->>Kitchen: Deliver OrderDinner
        Kitchen->>SB: Schedule DinnerIsReady (5 s)
        SB-->>Router: DinnerIsReady via kitchen-events
        Router-->>Board: DinnerIsReady
        Router-->>Saga: DinnerIsReady
    end
    Saga->>Saga: Buffer TableServed and call Finish when both are ready
    Saga->>Saga: Save event with no active state
    Saga->>Router: Publish TableServed
    Router-->>Board: TableServed
    Saga->>Saga: Delete record after successful dispatch

    opt Query the order
        Guest->>API: GET /orders/{id}
        API->>Router: Query GetOrder
        Router->>Query: GetOrder
        Query-->>Router: OrderView from board
        Router-->>API: OrderView
        API-->>Guest: Order status and ready times
    end
```

The menu request starts both broker queries together. Each worker sends its answer back to the waiting API.

```mermaid
sequenceDiagram
    actor Guest
    participant API as Front of house API
    participant SB as Azure Service Bus
    participant Kitchen
    participant RMQ as RabbitMQ
    participant Bar

    Guest->>API: GET /menu
    par Get dishes
        API->>SB: Send GetDishes to kitchen-queries
        SB->>Kitchen: Deliver GetDishes
        Kitchen-->>SB: Reply to front-of-house-answers session
        SB-->>API: GetDishes answer
    and Get drinks
        API->>RMQ: Send GetDrinks to bar-queries
        RMQ->>Bar: Deliver GetDrinks
        Bar-->>RMQ: Reply via direct reply-to
        RMQ-->>API: GetDrinks answer
    end
    API-->>Guest: Menu result with both answers
```

The saga's code doesn't name a transport. It sends `OrderDrinks` and `OrderDinner` through the same context, and each goes where its type is routed in the API's [Program.cs](Route66.Demo.Mixed.Api/Program.cs).

## What you need

Use the .NET 10 SDK at the repository root. Start RabbitMQ 4.4 with Docker Compose using the RabbitMQ demo's [compose file](../rabbitmq/compose.yaml).

```sh
docker compose -f demo/rabbitmq/compose.yaml up -d
docker compose -f demo/rabbitmq/compose.yaml logs rabbitmq
```

Wait for `Server startup complete`. Follow the [Service Bus setup](../servicebus/README.md#what-you-need) to set `ConnectionStrings__ServiceBus` in both the API and kitchen terminals. These processes require a namespace with topics and a policy that can manage, send and listen.

The API and bar read `ConnectionStrings:RabbitMq` from their respective `appsettings.json` files. If you remap the host port, set `ConnectionStrings__RabbitMq` for both processes as described in the [RabbitMQ setup](../rabbitmq/README.md#running-it).

## Running it

Use a separate terminal for each host. Start the bar and kitchen before the API on `http://localhost:5069`.

```sh
dotnet run --project demo/mixed/Route66.Demo.Mixed.Bar
dotnet run --project demo/mixed/Route66.Demo.Mixed.Kitchen
dotnet run --project demo/mixed/Route66.Demo.Mixed.Api
```

The hosts use `EnsureCreated` at startup. The entity names differ from the other demos, so this demo can share their brokers.

| Entity | RabbitMQ | Service Bus |
|---|---|---|
| Command and query queues | `bar-orders`, `bar-queries` | `kitchen-orders`, `kitchen-queries` |
| Ready events | `bar-events` topic exchange bound to `front-of-house` with `drinks.ready` | `kitchen-events` topic with a `front-of-house` subscription selecting `DinnerIsReady` |
| Answers | Direct reply-to | `front-of-house-answers` queue with sessions enabled |

Each new RabbitMQ queue is a quorum queue with a corresponding `.dead-letter` queue.

## Trying it

Open [Route66.Demo.Mixed.Api.http](Route66.Demo.Mixed.Api/Route66.Demo.Mixed.Api.http) or use Bash with `curl` and `jq`. Wait until all three hosts are running. Check the initial menu, place an order and inspect the active saga.

```bash
api=http://localhost:5069
curl -fsS "$api/menu" | jq
id=$(curl -fsS "$api/orders" -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-4' \
    -d '{"table":4,"dish":"Risotto","drink":"Negroni"}' | jq -er .orderId)
curl -i "$api/orders/$id/saga"
sleep 3
curl -fsS "$api/orders/$id" | jq
sleep 3
curl -fsS "$api/orders/$id" | jq
curl -i "$api/orders/$id/saga"
curl -fsS "$api/menu/drinks" -H 'X-Correlation-Id: menu-1' | jq
curl -fsS "$api/menu/dishes" | jq
```

Typically `drinksReadyAt` appears after about two seconds, then `dinnerReadyAt` after five. Broker transit times vary. Repeat the board GET until the status changes to `served`. At that point the saga endpoint returns 404. On a fresh run the bar has poured one Negroni and the kitchen has nine portions of risotto left.

Search each log for `CorrelationId:table-4` to follow the order across the brokers. The first ready event causes the API to log which item is missing. The second causes it to serve both together. Look for `CorrelationId:menu-1` in the bar logs to trace the separate drinks query.

| Message | Kind | Transport | From → to |
|---|---|---|---|
| `TakeOrder` | Command | Direct | `POST /orders` → the API's handler |
| `OrderTaken` | Event | Direct | The API → its board, and the table saga, which it starts |
| `OrderDrinks` | Command | RabbitMQ, the `bar-orders` queue | The table saga → the bar |
| `DrinksAreReady` | Event, scheduled | RabbitMQ, exchange `bar-events` with routing key `drinks.ready` | The bar → the API's board and saga |
| `OrderDinner` | Command | Service Bus, the `kitchen-orders` queue | The table saga → the kitchen |
| `DinnerIsReady` | Event, scheduled | Service Bus, the `kitchen-events` topic | The kitchen → the API's board and saga |
| `TableServed` | Event | Direct | The table saga → the API's board |
| `GetOrder` | Query | Direct | `GET /orders/{id}` → the API's handler |
| `GetDishes` | Query | Service Bus, `kitchen-queries` with answers via `front-of-house-answers` | `GET /menu/dishes` → kitchen → API |
| `GetDrinks` | Query | RabbitMQ, `bar-queries` with direct reply-to | `GET /menu/drinks` → bar → API |

The API sets `QueryTimeout` to five seconds on each broker. The controller returns HTTP 504 when a query times out and 502 when the remote handler reports a failure.

## The code

- [Program.cs](Route66.Demo.Mixed.Api/Program.cs) calls `UseDirect`, `UseAzureServiceBus` and `UseRabbitMq` in one `AddRoute66`. The [controllers](Route66.Demo.Mixed.Api/Controllers) inject `ICommandRouter` and `IQueryRouter` without choosing transports.
- [TableSaga.cs](Route66.Demo.Mixed.Api/Sagas/TableSaga.cs) sends both commands after saving its state. Each ready event is a continuation because either can arrive last. Once both flags are true, the handler buffers `TableServed` and calls `context.Finish()`. An unconditional `EndsWith` on either event could close a table while it still waits for the other.
- A failed send leaves pending messages in the saga record for the next step or background resender to retry. Each worker uses `RememberHandledMessages` to track CloudEvents source and ID pairs in memory for one hour. Redelivery can repeat work after a restart, after the cache expires or when concurrent processing races.
- The API's `IQueryRouter` sends `GetDishes` and `GetDrinks` using the same method as the Direct `GetOrder`. The API configures `Query<T>().To(queue)` on each broker and an `AnswerQueue` on Service Bus. The kitchen and bar receive the queries with ordinary query handlers. See [queries over brokers](../../README.md#queries-over-brokers).

## Testing arrival order and timeouts

With both brokers still running, stop only the bar. Place another order, wait for the kitchen and check `/orders/{id}/saga`. You should see `DinnerReady` true and `DrinksReady` false. The drinks command waits on `bar-orders`. The board remains `ordered`.

Request `GET /menu/drinks` while the bar is stopped to exercise the five-second timeout. `GET /menu/dishes` should still work. Restart the bar and watch the outstanding order progress to `served`. Keep the API running throughout, since its board and saga store are in memory.

## Operations exercise

The API explicitly maps two status-only probes. `GET /health/live` checks the process. `GET /health/ready` checks the two local subscriptions and the saga worker. Wait for the first complete worker sweep. No management API is mapped.

Use a synthetic order from the example above. Stop only the bar process and place an order. The local API subscription can stay healthy while the drinks command waits in the bar queue. Check the bar's own health and native backlog separately. Restart the bar and verify one served order. In a disposable environment, interrupt just the API's RabbitMQ connection to exercise its local receiver. Expect degraded readiness during the ten-second recovery window and HTTP 503 on persistent loss. Liveness should stay healthy. Restore connectivity and verify readiness and the original order before placing another.

The [incident guide](../../docs/operations.md) also covers an isolated board outage, single-item repair and restart with durable storage. The mixed demo uses volatile storage. Keep all test data synthetic.

## Afterwards

Stop the three processes. If the RabbitMQ demo is also running, wait until it has finished before stopping the shared broker.

```sh
docker compose -f demo/rabbitmq/compose.yaml down
```

Remove only the Azure resources you created for testing. Follow the [Service Bus cleanup instructions](../servicebus/README.md#afterwards) if you provisioned a shared test namespace.
