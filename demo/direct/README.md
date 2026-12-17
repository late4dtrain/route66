# Direct demo

The [Direct API](Route66.Demo.Direct/README.md) handles every message in one process. Use the .NET 10 SDK from the repository root. No broker or database is required.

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
    Saga->>Saga: Buffer CookDinner
    Saga->>Router: ScheduleSend CheckOnDinner (+20 s)
    Router->>Scheduler: Hold CheckOnDinner until due
    Saga->>Saga: Save state with CookDinner
    Saga->>Router: Send CookDinner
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
        opt Check still scheduled
            Saga->>Router: Cancel CheckOnDinner
        end
        Saga->>Saga: EndsWith completes saga and removes state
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
| `POST /dinners` | `OrderDinner`, a command | One handler publishes `DinnerOrdered` to the board and the saga. |
| `GET /dinners/{id}` | `GetDinner`, a query | Answered from the dinner board that the event handlers keep |
| `POST /dinners/{id}/serve?inSeconds=5` | `ServeDinner`, scheduled command | Returns a `scheduledMessageId` and delivery time. The default delay is five seconds. |
| `DELETE /dinners/{id}/serve/{scheduledMessageId}` | Cancel scheduled `ServeDinner` | Withdraws a pending command or returns 409 once it's too late. |
| `POST /dinners/{id}/reviews` | `DinnerReviewed`, an event | Published to both the board and the chef. |
| `GET /dinners/{id}/saga` | Direct store read | Returns the dinner saga's stored state while it runs. |

## Trying it

In a second terminal, use Bash, `curl` and `jq` to capture the ID returned by the order's HTTP 202 response. The [demo index](../README.md#first-run) also has a PowerShell walkthrough.

```bash
api=http://localhost:5066
id=$(curl -fsS "$api/dinners" -H 'Content-Type: application/json' -H 'X-Correlation-Id: table-12' \
    -d '{"dish":"Risotto","guests":2}' | jq -er .dinnerId)
dinner="$api/dinners/$id"
curl -fsS "$dinner" | jq
sleep 4
curl -fsS "$dinner/saga" | jq
```

The board starts as `ordered`. After the three-second cooking delay, the saga should show `Status` set to `cooked` and a `ScheduledCheckId`. Schedule serving one minute ahead and withdraw it.

```bash
serve=$(curl -fsS -X POST "$dinner/serve?inSeconds=60" | jq -er .scheduledMessageId)
curl -i -X DELETE "$dinner/serve/$serve"
curl -fsS "$dinner/saga" | jq
```

HTTP 204 means the scheduler removed that `ServeDinner` command. The saga remains active and its separate reminder still fires. If you wait, the saga logs a warning every 20 seconds for up to three checks. Even after the last check it waits for `DinnerServed`.

Schedule serving again. This time let it run and leave a review.

```bash
curl -fsS -X POST "$dinner/serve?inSeconds=5" | jq
sleep 6
curl -i "$dinner/saga"
curl -i "$dinner/reviews" -H 'Content-Type: application/json' \
    -d '{"stars":5,"comment":"Perfectly al dente."}'
curl -fsS "$dinner" | jq
```

`DinnerSaga` implements `IEndSagaHandler<DinnerSagaState, DinnerServed>` and maps `.EndsWith<DinnerServed>(message => message.DinnerId)`. The handler cancels any outstanding check. When it returns successfully, Route66 finishes the saga automatically. The saga endpoint now returns 404, while the board still shows `served` and five stars. The chef's log contains the comment.

For a workflow that decides its own outcome, see [conditional completion in the mixed demo](../mixed/README.md#the-code) and [saga completion and cancellation](../../src/Late4dTrain.Route66.Sagas/README.md).

## Optional PostgreSQL inbox

This variation records requests for extra dinner ticket copies. It adds a single [transactional inbox](../../src/Late4dTrain.Route66.Inbox.PostgreSql/README.md) command. The original dinner board, saga and scheduler stay in memory. The default build omits the database provider.

Stop the default API. Choose an isolated PostgreSQL database and create the business table once in that database.

```sql
CREATE TABLE public.route66_demo_tickets (
    dinner_id uuid PRIMARY KEY,
    copies integer NOT NULL
);
```

Supply `ConnectionStrings__DinnerTickets` privately through the host environment. The demo user needs permission to create the `public.route66_demo_inbox` receipt table and its index and to read and write both tables. Start the optional build from the repository root.

```sh
dotnet run --project demo/direct/Route66.Demo.Direct -p:Route66InboxDemo=true
```

Order a dinner in the [request collection](Route66.Demo.Direct/Route66.Demo.Direct.http), then run its last three requests. Alternatively use Bash with `dinner` from [Trying it](#trying-it) for a fresh order.

```bash
request=33559883-9e92-46c4-93c4-82453058b657
curl -fsS -X POST "$dinner/ticket-copies/$request" | jq .copies
curl -fsS -X POST "$dinner/ticket-copies/$request" | jq .copies
curl -fsS -X POST "$dinner/ticket-copies/ffc1bdd0-3204-4a7d-a916-7c157e1b823b" | jq .copies
```

Expect **1, 1, 2**. Each call sends a command under an ID derived from the dinner ID and request ID. The [handler](Route66.Demo.Direct/Tickets/RecordTicketCopyHandler.cs) increments the count using both `IInboxSession.Connection` and `IInboxSession.Transaction`. Its write and the receipt commit together. Failure before commit rolls back both. The second request finds the committed receipt and skips the increment. A new request ID counts another copy. A separate read returns the current total.

You can restart the optional app and repeat the last URL. The counter remains at two while its receipt is retained. Ticket records are independent of the in-memory board, so the endpoint accepts a dinner ID even after the board resets. Cleanup defaults to seven days of receipt retention. After a receipt is purged, the same request can increment again. Stop the API and run the original command without the opt-in property to return to the default demo.

## The code

| File | What it is |
|---|---|
| [Program.cs](Route66.Demo.Direct/Program.cs) | Direct send and receive routes, handler registration, saga mappings and the conversation per request |
| [Controllers/DinnersController.cs](Route66.Demo.Direct/Controllers/DinnersController.cs) | HTTP endpoints for sending, querying, scheduling, cancelling and publishing |
| [Messages/](Route66.Demo.Direct/Messages) | The commands, events and query |
| [Handlers/](Route66.Demo.Direct/Handlers) | One handler per command and query, and two for events |
| [Sagas/DinnerSaga.cs](Route66.Demo.Direct/Sagas/DinnerSaga.cs) | How the saga changes its state, sends commands and schedules reminders |

Direct messages never leave the process, so they don't need names on the wire.

**Saga state** lives in the in-memory store, so it's lost when the demo stops. See the [sagas guide](../../src/Late4dTrain.Route66.Sagas/README.md) for durable stores.

## The logs

The log scope identifies the current `MessageType`, `MessageId` and `CorrelationId`. A message sent from a handler also has a `CausationId`. Nested Direct handlers show the full chain, such as `OrderDinner` → `DinnerOrdered` → `CookDinner`.

```
info: …OrderDinnerHandler => MessageType:…OrderDinner MessageId:7f0a909b-… CorrelationId:table-7 Taking an order for Ramen, for 1.
info: …CookDinnerHandler  => …OrderDinner … => …DinnerOrdered … CausationId:7f0a909b-… => …CookDinner … Cooking Ramen; it'll be ready in 00:00:03.
```

For logs of each message Route66 handles, schedules and cancels, restart the API with Debug logging.

```sh
dotnet run --project demo/direct/Route66.Demo.Direct -- --Logging:LogLevel:Late4dTrain.Route66=Debug
```
