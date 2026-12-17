# RabbitMQ demo

The [API](Route66.Demo.RabbitMq.Api/README.md) takes orders over HTTP, sends them to the [kitchen](Route66.Demo.RabbitMq.Kitchen/README.md) and keeps a dinner board. The kitchen schedules a ready event using the [shared contracts](Route66.Demo.RabbitMq.Contracts/README.md).

Compare this with the [Service Bus demo](../servicebus/README.md). Both expose the same HTTP requests. RabbitMQ routes scheduled messages immediately, then each destination quorum queue holds its copy until delivery. A chase already in the queue cannot be withdrawn.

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
    Note over RMQ: Route via dinner-events now, then hold all three copies for 5 s
    par API board queue
        RMQ-->>API: DinnerIsReady from api-dinner-events
        API->>Board: Mark dinner ready
    and API notification queue
        RMQ-->>API: DinnerIsReady from api-dinner-notifications
        API->>API: Record notification
    and Kitchen queue
        RMQ-->>Kitchen: DinnerIsReady from kitchen-dinner-events
        Kitchen->>Kitchen: Clear station
    end

    opt Chase scheduled
        Guest->>API: POST /dinners/{id}/chase?inSeconds=10
        API->>RMQ: Schedule ChaseDinner in chase-dinner
        opt Cancellation attempted
            Guest->>API: DELETE /dinners/chases/{scheduledMessageId}
            API->>API: Transport reports cancellation unsupported
            API-->>Guest: HTTP 409, chase remains scheduled
        end
        RMQ->>Kitchen: Deliver ChaseDinner when due
    end
```

`DinnerIsReady` is published once to the `dinner-events` exchange. The API's `order-board` and `notifications` endpoints have separate queues. The kitchen retains `kitchen-dinner-events`. All three use the `dinner.ready` routing key. [Simulate a board outage](../README.md#one-event-two-independent-subscribers) to see one subscriber retry independently. The demo's receipts and recovery records are volatile.

## Running it

Use the .NET 10 SDK and Docker Compose. From the repository root, start the RabbitMQ 4.4 service in [compose.yaml](compose.yaml). Wait for `Server startup complete` in its logs. The management UI is at `http://localhost:15672` and uses the demo account configured by Compose.

```sh
docker compose -f demo/rabbitmq/compose.yaml up -d
docker compose -f demo/rabbitmq/compose.yaml logs rabbitmq
```

Start the kitchen in one terminal and the API in another. The API listens on `http://localhost:5068`.

```sh
dotnet run --project demo/rabbitmq/Route66.Demo.RabbitMq.Kitchen
dotnet run --project demo/rabbitmq/Route66.Demo.RabbitMq.Api
```

Both read `ConnectionStrings:RabbitMq` from `appsettings.json`. If port 5672 is taken, remap its host port in Compose and set `ConnectionStrings__RabbitMq` in each process's environment to the matching broker URI. Keep the container port at 5672.

Each host calls `EnsureCreated` at startup to declare the resources it uses. On an empty broker, the two hosts create the quorum queues, a `.dead-letter` queue for each one, the `dinner-events` topic exchange and all three bindings.

## Trying it

Wait for both hosts to start. Open [Route66.Demo.RabbitMq.Api.http](Route66.Demo.RabbitMq.Api/Route66.Demo.RabbitMq.Api.http) or use Bash with `curl` and `jq`.

```bash
api=http://localhost:5068
id=$(curl -fsS "$api/dinners" -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
    -d '{"dish":"Risotto","guests":2}' | jq -er .dinnerId)
curl -fsS "$api/dinners/$id" | jq
chase=$(curl -fsS -X POST "$api/dinners/$id/chase?inSeconds=10" \
    -H 'X-Correlation-Id: table-12' | jq -er .scheduledMessageId)
curl -i -X DELETE "$api/dinners/chases/$chase"
sleep 6
curl -fsS "$api/dinners/$id" | jq
```

Expect HTTP 409 for the DELETE and a board status that changes from `ordered` to `ready` after about five seconds. The kitchen still receives the chase ten seconds after it was scheduled.

Search for `CorrelationId:table-12` in both logs. The kitchen clears its station and the API marks the dinner ready when each receives its copy of `DinnerIsReady`.

| Endpoint | Message | RabbitMQ |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | Published through the default exchange to the `order-dinner` queue |
| `GET /dinners/{id}` | `GetDinner`, a query | The API answers it directly. See [Mixed](../mixed/README.md) for broker queries. |
| `POST /dinners/{id}/chase?inSeconds=10` | `ChaseDinner`, scheduled | The `chase-dinner` quorum queue holds it until due. |
| `DELETE /dinners/chases/{scheduledMessageId}` | Attempt to cancel `ChaseDinner` | The transport returns false and the API responds with HTTP 409. |

## The code

The [API](Route66.Demo.RabbitMq.Api/Program.cs) receives `DinnerIsReady` and explicitly names the exchange and routing key with `BoundTo`. The [kitchen](Route66.Demo.RabbitMq.Kitchen/Program.cs) also publishes that event, so `EnsureCreated` infers the binding from its publish route. The kitchen uses `RememberHandledMessages` to skip redeliveries of the same CloudEvents source and ID for one hour in the current process.

## Troubleshooting

- If ready events arrive immediately, check that the receiving queues are quorum queues on RabbitMQ 4.4 or later. `EnsureCreated` leaves existing queue types unchanged.
- If the board stays `ordered`, inspect the `dinner.ready` binding for `api-dinner-events`. If `notified` stays false, check `api-dinner-notifications`. All bindings must exist when the kitchen schedules the event. The [transport guide](../../src/Late4dTrain.Route66.RabbitMq/README.md) covers dead letters and redelivery.

## Afterwards

Stop both processes. The [mixed demo](../mixed/README.md) uses this same Compose service, so stop the broker only after both demos are done.

```sh
docker compose -f demo/rabbitmq/compose.yaml down
```
