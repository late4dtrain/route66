# Mixed demo

One restaurant on three transports at once. The front of house uses Direct routes; it orders dinner from the kitchen over Azure Service Bus, and drinks from the bar over RabbitMQ:
- **Route66.Demo.Mixed.Api**, the front of house, takes orders over HTTP and keeps a board of them. A saga serves each table its drinks and dinner together.
- **Route66.Demo.Mixed.Kitchen** speaks only Service Bus: it cooks dinners, publishes when each is ready, and answers queries about the portions it has left.
- **Route66.Demo.Mixed.Bar** speaks only RabbitMQ: it pours drinks, publishes when they're ready, and answers queries about what it has poured.

They share their messages through **Route66.Demo.Mixed.Contracts**.

```mermaid
sequenceDiagram
    actor Guest
    participant API as Front of house API
    participant Router as Direct router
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
    par Order drinks
        Saga->>RMQ: Send OrderDrinks to bar-orders
        RMQ->>Bar: Deliver OrderDrinks
        Bar->>RMQ: Schedule DrinksAreReady (2 s)
        RMQ-->>Router: DrinksAreReady via bar-events
        Router-->>Board: DrinksAreReady
        Router-->>Saga: DrinksAreReady
    and Order dinner
        Saga->>SB: Send OrderDinner to kitchen-orders
        SB->>Kitchen: Deliver OrderDinner
        Kitchen->>SB: Schedule DinnerIsReady (5 s)
        SB-->>Router: DinnerIsReady via kitchen-events
        Router-->>Board: DinnerIsReady
        Router-->>Saga: DinnerIsReady
    end
    Saga->>Router: Publish TableServed when both are ready
    Router-->>Board: TableServed

    opt Query the order
        Guest->>API: GET /orders/{id}
        API->>Router: Query GetOrder
        Router->>Query: GetOrder
        Query-->>Router: OrderView from board
        Router-->>API: OrderView
        API-->>Guest: Order status and ready times
    end
```

Menu queries use the same routers and return their answers to the requesting API call:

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

- **Docker,** for RabbitMQ 4.4. Start it with the RabbitMQ demo's [compose file](../rabbitmq/compose.yaml):

  ```sh
  docker compose -f demo/rabbitmq/compose.yaml up -d
  ```
- **A Service Bus namespace,** Standard tier or above, and a connection string with Manage, Send and Listen; the [Service Bus demo](../servicebus/README.md#what-you-need) says how to get one. Every application that uses it reads it from `ConnectionStrings:ServiceBus`, so set it in each terminal that runs the kitchen or the API:

  ```sh
  export ConnectionStrings__ServiceBus="Endpoint=sb://…"
  ```

The API and the bar connect to RabbitMQ with `ConnectionStrings:RabbitMq` from their `appsettings.json`. If port 5672 is taken, change the compose file's port mapping and set `ConnectionStrings__RabbitMq` too, for example to `amqp://route66:route66@localhost:5673/`.

## Running it

Each in its own terminal: the bar, the kitchen, then the API on `http://localhost:5069`.

```sh
dotnet run --project demo/mixed/Route66.Demo.Mixed.Bar
dotnet run --project demo/mixed/Route66.Demo.Mixed.Kitchen
dotnet run --project demo/mixed/Route66.Demo.Mixed.Api
```

Each application declares what it uses at startup, with `EnsureCreated`:
- **On RabbitMQ:** the quorum queues `bar-orders`, `bar-queries` and `front-of-house`, each with a `.dead-letter` queue, and the topic exchange `bar-events` with the binding to `front-of-house`. Answers need nothing: they come back through direct reply-to.
- **On Service Bus:** the queues `kitchen-orders` and `kitchen-queries`; the queue `front-of-house-answers`, with sessions, for answers; the topic `kitchen-events`, and its subscription `front-of-house` with a rule that selects `DinnerIsReady`.

The names differ from the other demos', so this demo can share a namespace or a broker with them.

## Trying it

The requests are also in [Route66.Demo.Mixed.Api.http](Route66.Demo.Mixed.Api/Route66.Demo.Mixed.Api.http).

```sh
curl -i -X POST localhost:5069/orders -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-4' \
     -d '{"table":4,"dish":"Risotto","drink":"Negroni"}'     # note the orderId
curl localhost:5069/orders/<orderId>                         # drinksReadyAt after about two seconds, dinnerReadyAt after five, then "served"
curl localhost:5069/orders/<orderId>/saga                    # the table saga's state while it waits; 404 once the table is served
curl localhost:5069/menu/drinks -H 'X-Correlation-Id: menu-1' # asked of the bar over RabbitMQ: a Negroni poured
curl localhost:5069/menu/dishes                              # asked of the kitchen over Service Bus: a portion of risotto fewer
curl localhost:5069/menu                                     # both at once
```

**What the logs show:**
- **The bar:** pouring the Negroni.
- **The kitchen:** cooking the risotto.
- **The API:** taking the order, then "Negroni is ready; waiting for Risotto", then serving both together.
- **All three:** `CorrelationId:table-4`, the conversation the order began, across both brokers and back.
- **The menu:** the bar or the kitchen "telling the front of house" about its drinks or dishes, in the conversation of the request that asked (`CorrelationId:menu-1`). With `Late4dTrain.Route66` at `Debug`, the API logs each query sent and how long its answer took.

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
| `GetDishes` | Query | Service Bus, the `kitchen-queries` queue; the answer to `front-of-house-answers` | `GET /menu/dishes` → the kitchen, and back |
| `GetDrinks` | Query | RabbitMQ, the `bar-queries` queue; the answer by direct reply-to | `GET /menu/drinks` → the bar, and back |

**When the kitchen or the bar doesn't answer:** each query waits five seconds, the `QueryTimeout` the API sets, and the endpoint returns 504. If the handler in the kitchen or the bar throws, the error comes back at once, and the endpoint returns 502.

## The code

- **API:** [Program.cs](Route66.Demo.Mixed.Api/Program.cs) calls `UseDirect`, `UseAzureServiceBus` and `UseRabbitMq` in one `AddRoute66`, and routes each message type to one of them. Its [controllers](Route66.Demo.Mixed.Api/Controllers) inject `ICommandRouter` and `IQueryRouter`, and don't know where anything goes.
- **Table saga:** [TableSaga.cs](Route66.Demo.Mixed.Api/Sagas/TableSaga.cs) holds its two orders until its state is saved, then sends them. It keeps both ready messages as continuations and calls `Finish()` when the second one arrives. If a send fails, the orders stay with the saga and go again with its next message. So the bar and the kitchen may see an order twice; they call `RememberHandledMessages`, and pour or cook it once.
- **Queries:** the API's `IQueryRouter` sends `GetDishes` and `GetDrinks` like the API's Direct `GetOrder`. Only the routes differ: `Query<T>().To(queue)` on each broker, and Service Bus's `AnswerQueue`. The kitchen and the bar answer with ordinary `IQueryHandler`s, received with `Receive<T>().From(queue)`. See [Queries over brokers](../../README.md#queries-over-brokers).
- **Kitchen and bar:** each uses only its own broker. Neither knows the other exists, or that the front of house uses both.
- **EnsureCreated:** it runs at startup in these demos. Elsewhere, the queues, exchange, topic and subscription would come from infrastructure code.

## Afterwards

```sh
docker compose -f demo/rabbitmq/compose.yaml down
```

Delete the Service Bus entities, or the namespace, as the [Service Bus demo](../servicebus/README.md) describes.
