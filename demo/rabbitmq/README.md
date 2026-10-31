# RabbitMQ demo

The [Service Bus demo](../servicebus/README.md)'s restaurant over RabbitMQ, set up in code:
- **Route66.Demo.RabbitMq.Api** takes orders over HTTP, sends them to the kitchen, and keeps a board of dinners.
- **Route66.Demo.RabbitMq.Kitchen** handles the orders, and publishes when each dinner is ready.

They share their messages through **Route66.Demo.RabbitMq.Contracts**.

```mermaid
sequenceDiagram
    actor Guest
    participant API
    participant RMQ as RabbitMQ
    participant Kitchen
    participant Board as API dinner board

    Guest->>API: POST /dinners
    API->>RMQ: Send OrderDinner through default exchange
    RMQ->>Kitchen: Deliver from order-dinner
    Kitchen->>RMQ: Schedule DinnerIsReady (5 s)
    Note over RMQ: Publish to dinner-events with routing key dinner.ready when due
    par API queue
        RMQ-->>API: DinnerIsReady from api-dinner-events
        API->>Board: Mark dinner ready
    and Kitchen queue
        RMQ-->>Kitchen: DinnerIsReady from kitchen-dinner-events
        Kitchen->>Kitchen: Clear station
    end

    opt Chase scheduled
        Guest->>API: POST /dinners/{id}/chase?inSeconds=10
        API->>RMQ: Schedule ChaseDinner in chase-dinner
        alt Cancellation attempted
            Guest->>API: DELETE /dinners/chases/{scheduledMessageId}
            API->>RMQ: Cancel scheduled ChaseDinner
            RMQ-->>API: Not supported; chase remains scheduled
        else Chase is due
            RMQ->>Kitchen: Deliver ChaseDinner
        end
    end
```

`DinnerIsReady` is published once to the `dinner-events` exchange. The API's `api-dinner-events` queue and the kitchen's `kitchen-dinner-events` queue are both bound to `dinner.ready`, so each separate application gets a copy. Pods sharing one queue divide that queue's deliveries.

## Running it

Start RabbitMQ 4.4 with the [compose file](compose.yaml). The management UI is then at `http://localhost:15672`, with user and password `route66`.

```sh
docker compose -f demo/rabbitmq/compose.yaml up -d
```

In one terminal, the kitchen; in another, the API, on `http://localhost:5068`:

```sh
dotnet run --project demo/rabbitmq/Route66.Demo.RabbitMq.Kitchen
dotnet run --project demo/rabbitmq/Route66.Demo.RabbitMq.Api
```

Both connect with `ConnectionStrings:RabbitMq` from their `appsettings.json`.
- **Port 5672 is taken** (by another RabbitMQ, say): change the compose file's port mapping, and set the connection string in both terminals, for example `export ConnectionStrings__RabbitMq=amqp://route66:route66@localhost:5673/`.
- **What's declared at startup:** both applications call `EnsureCreated` and declare what they use:
  - quorum queues, each with a `.dead-letter` queue;
  - the topic exchange `dinner-events`;
  - the bindings.

## Trying it

The requests are also in [Route66.Demo.RabbitMq.Api.http](Route66.Demo.RabbitMq.Api/Route66.Demo.RabbitMq.Api.http).

```sh
curl -i -X POST localhost:5068/dinners -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
     -d '{"dish":"Risotto","guests":2}'                          # note the dinnerId
curl localhost:5068/dinners/<dinnerId>                           # "ordered", then "ready" about five seconds later
curl -X POST 'localhost:5068/dinners/<dinnerId>/chase?inSeconds=10' -H 'X-Correlation-Id: table-12'   # note the scheduledMessageId
curl -i -X DELETE localhost:5068/dinners/chases/<scheduledMessageId>                                   # 409: RabbitMQ can't withdraw it
```

**What the logs show:**
- **The kitchen:** cooking, the chase ten seconds later (it couldn't be cancelled), and clearing the station once `DinnerIsReady` arrives.
- **The API:** the same `DinnerIsReady`, marking the dinner ready.
- **Both:** `CorrelationId:table-12`, the conversation the order began.

| Endpoint | Message | RabbitMQ |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | Published through the default exchange to the `order-dinner` queue |
| `GET /dinners/{id}` | `GetDinner`, a query | None: the API answers it directly. Queries can go over a broker too; the [mixed demo](../mixed/README.md) sends some. |
| `POST /dinners/{id}/chase?inSeconds=10` | `ChaseDinner`, scheduled | Routed at once; the `chase-dinner` quorum queue holds it until it's due |
| `DELETE /dinners/chases/{scheduledMessageId}` | | Always 409: quorum queues can't withdraw a particular waiting message |

## The code

The routes are in each application's [Program.cs](Route66.Demo.RabbitMq.Api/Program.cs).
- **API:** it sends `OrderDinner` and `ChaseDinner` to their queues. It receives `DinnerIsReady` from its own queue, and `BoundTo` names the exchange and routing key that queue is bound to.
- **Kitchen:**
  - it publishes `DinnerIsReady` to `dinner-events` with routing key `dinner.ready`;
  - it receives it on its own queue too, and `EnsureCreated` works out that binding from the publish route, so the kitchen needs no `BoundTo`;
  - it calls `RememberHandledMessages`, so a redelivered order isn't cooked twice.
- **EnsureCreated:** it runs at startup in these demos. Elsewhere, the queues and exchange would come from infrastructure code.

## Afterwards

```sh
docker compose -f demo/rabbitmq/compose.yaml down
```
