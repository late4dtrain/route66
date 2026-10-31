# Direct demo

An API whose messages never leave the process. It shows commands, a query, an event with two handlers, scheduling and cancelling, and a saga.

```sh
dotnet run --project demo/direct/Route66.Demo.Direct
```

It listens on `http://localhost:5066`. The requests below are also in [Route66.Demo.Direct.http](Route66.Demo.Direct/Route66.Demo.Direct.http).

## What happens to a dinner

```mermaid
sequenceDiagram
    actor Guest
    participant API
    participant Router as Direct router
    participant Scheduler as Direct scheduler
    participant Order as OrderDinnerHandler
    participant Board as DinnerBoardProjection
    participant Saga as DinnerSaga
    participant Cook as CookDinnerHandler
    participant Serve as ServeDinnerHandler
    participant Chef as ChefHandler
    participant Query as GetDinnerHandler

    Guest->>API: POST /dinners
    API->>Router: Send OrderDinner
    Router->>Order: OrderDinner
    Order->>Router: Publish DinnerOrdered
    Router-->>Board: DinnerOrdered
    Router-->>Saga: DinnerOrdered (starts saga)
    Saga->>Router: Send CookDinner
    Saga->>Router: ScheduleSend CheckOnDinner (+20 s)
    Router->>Scheduler: Hold CheckOnDinner until due
    Router->>Cook: CookDinner
    Cook->>Router: SchedulePublish DinnerCooked (+3 s)
    Router->>Scheduler: Hold DinnerCooked until due
    Scheduler->>Scheduler: Wait 3 seconds
    Scheduler->>Router: Dispatch DinnerCooked
    Router-->>Board: DinnerCooked
    Router-->>Saga: DinnerCooked

    opt Dinner is still waiting after 20 seconds
        Scheduler->>Scheduler: Wait until CheckOnDinner is due
        Scheduler->>Router: Dispatch CheckOnDinner
        Router-->>Saga: CheckOnDinner
        Saga->>Router: ScheduleSend another CheckOnDinner
        Router->>Scheduler: Hold next check until due
    end

    opt Dinner status requested
        Guest->>API: GET /dinners/{id}
        API->>Router: Query GetDinner
        Router->>Query: GetDinner
        Query-->>Router: DinnerView from board
        Router-->>API: DinnerView
        API-->>Guest: Dinner status
    end

    Guest->>API: POST /dinners/{id}/serve?inSeconds=5
    API->>Router: ScheduleSend ServeDinner (+5 s)
    Router->>Scheduler: Hold ServeDinner until due
    alt Cancelled before delivery
        Guest->>API: DELETE /dinners/{id}/serve/{scheduledMessageId}
        API->>Router: Cancel scheduled ServeDinner
        Router->>Scheduler: Cancel ServeDinner
        Router-->>API: NoContent
    else Serve is delivered
        Scheduler->>Scheduler: Wait 5 seconds
        Scheduler->>Router: Dispatch ServeDinner
        Router->>Serve: ServeDinner
        Serve->>Router: Publish DinnerServed
        Router-->>Board: DinnerServed
        Router-->>Saga: DinnerServed
        Saga->>Router: Cancel CheckOnDinner; EndsWith completes saga
    end

    opt Review posted
        Guest->>API: POST /dinners/{id}/reviews
        API->>Router: Publish DinnerReviewed
        Router-->>Board: DinnerReviewed
        Router-->>Chef: DinnerReviewed
    end
```

| Endpoint | Message | What it shows |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | One handler, which publishes `DinnerOrdered`; two handlers react to that |
| `GET /dinners/{id}` | `GetDinner`, a query | Answered from the dinner board that the event handlers keep |
| `POST /dinners/{id}/serve?inSeconds=5` | `ServeDinner`, scheduled command | Sent later; the response's `scheduledMessageId` cancels it |
| `DELETE /dinners/{id}/serve/{scheduledMessageId}` | | Cancels serving; answers 409 once it's too late |
| `POST /dinners/{id}/reviews` | `DinnerReviewed`, an event | Published to two handlers: the board and the chef |
| `GET /dinners/{id}/saga` | | The dinner saga's stored state, while it runs |

## Trying it

```sh
curl -i -X POST localhost:5066/dinners -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
     -d '{"dish":"Risotto","guests":2}'                    # note the dinnerId
curl localhost:5066/dinners/<dinnerId>                     # "ordered", then "cooked" three seconds later
curl localhost:5066/dinners/<dinnerId>/saga                # the saga's state, and its scheduled CheckOnDinner
curl -X POST 'localhost:5066/dinners/<dinnerId>/serve?inSeconds=5'
```

Wait five seconds, then check that the dinner is served:

```sh
curl localhost:5066/dinners/<dinnerId>                     # "served"; the saga is finished, so /saga answers 404
```

**Things to try:**
- **Make the table wait:** order a dinner and don't serve it for 20 seconds. The saga's `CheckOnDinner` comes due, and it logs a warning, up to three times.
- **Cancel serving:** order another dinner, wait until it is cooked, schedule its serve with `inSeconds=60`, then cancel it with the `DELETE` before it is due. Its board entry remains cooked.
- **Write a review:** post one to see an event reach two handlers.

## The code

| File | What it is |
|---|---|
| [Program.cs](Route66.Demo.Direct/Program.cs) | Handlers in the container, `UseDirect` and `UseSagas`, and the conversation per request |
| [Controllers/DinnersController.cs](Route66.Demo.Direct/Controllers/DinnersController.cs) | The endpoints: send, query, schedule, cancel, publish |
| [Messages/](Route66.Demo.Direct/Messages) | The commands, events and query |
| [Handlers/](Route66.Demo.Direct/Handlers) | One handler per command and query, and two for events |
| [Sagas/DinnerSaga.cs](Route66.Demo.Direct/Sagas/DinnerSaga.cs) | The saga: what it sends and schedules at each step, and its state |

**Message types aren't named here:** direct messages never leave the process, so they don't need names on the wire.

**Saga state** lives in the in-memory store, so it's lost when the demo stops. See the [sagas guide](../../src/Late4dTrain.Route66.Sagas/README.md) for durable stores.

## The logs

Each line ends with Route66's scope for the message being handled: its `MessageType`, `MessageId` and `CorrelationId`, and, for one sent from a handler, its `CausationId`. Direct messages are handled inside the handler that sent them, so a line shows the whole chain, `OrderDinner` → `DinnerOrdered` → `CookDinner`:

```
info: …OrderDinnerHandler => MessageType:…OrderDinner MessageId:7f0a909b-… CorrelationId:table-7 Taking an order for Ramen, for 1.
info: …CookDinnerHandler  => …OrderDinner … => …DinnerOrdered … CausationId:7f0a909b-… => …CookDinner … Cooking Ramen; it'll be ready in 00:00:03.
```

To see each message Route66 handles, schedules and cancels, turn its logs up to Debug:

```sh
dotnet run --project demo/direct/Route66.Demo.Direct -- --Logging:LogLevel:Late4dTrain.Route66=Debug
```
