# In-process demo

A minimal API whose messages never leave the process. It shows commands, a query, an event with two handlers, scheduling and cancelling, and a saga.

```sh
dotnet run --project demo/inprocess/Route66.Demo.InProcess
```

It listens on `http://localhost:5066`. The requests below are also in [Route66.Demo.InProcess.http](Route66.Demo.InProcess/Route66.Demo.InProcess.http).

## What happens to a dinner

```
POST /dinners ──OrderDinner──▶ OrderDinnerHandler ──DinnerOrdered──┬─▶ DinnerBoardProjection   (board: ordered)
                                                                   └─▶ DinnerSaga starts ──CookDinner──▶ CookDinnerHandler
                                                                         │ schedules CheckOnDinner (20 s)     │ schedules DinnerCooked (3 s)
                                                                         ▼                                    ▼
POST /dinners/{id}/serve ──ServeDinner (scheduled)──▶ ServeDinnerHandler ──DinnerServed──┐      DinnerCooked ──▶ board: cooked; saga: cooked
                                                                                         ├─▶ board: served
                                                                                         └─▶ saga cancels CheckOnDinner, and finishes
```

| Endpoint | Message | What it shows |
|---|---|---|
| `POST /dinners` | `OrderDinner`, a command | One handler, which publishes `DinnerOrdered`; two handlers react to that |
| `GET /dinners/{id}` | `GetDinner`, a query | Answered from the dinner board that the event handlers keep |
| `POST /dinners/{id}/serve?inSeconds=5` | `ServeDinner`, scheduled | Sent later; the response's `scheduledMessageId` cancels it |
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
curl localhost:5066/dinners/<dinnerId>                     # "served"; the saga is finished, so /saga answers 404
```

**Things to try:**
- **Make the table wait:** order a dinner and don't serve it for 20 seconds. The saga's `CheckOnDinner` comes due, and it logs a warning, up to three times.
- **Cancel serving:** schedule a serve a minute ahead, then cancel it with the `DELETE`.
- **Write a review:** post one to see an event reach two handlers.

## The code

| File | What it is |
|---|---|
| [Program.cs](Route66.Demo.InProcess/Program.cs) | Handlers in the container, `UseInProcess` and `UseSagas`, and the conversation per request |
| [DinnerEndpoints.cs](Route66.Demo.InProcess/DinnerEndpoints.cs) | The endpoints: send, query, schedule, cancel, publish |
| [Messages/](Route66.Demo.InProcess/Messages) | The commands, events and query |
| [Handlers/](Route66.Demo.InProcess/Handlers) | One handler per command and query, and two for events |
| [Sagas/DinnerSaga.cs](Route66.Demo.InProcess/Sagas/DinnerSaga.cs) | The saga: what it sends and schedules at each step, and its state |

**Message types aren't named here:** in-process messages never leave the process, so they don't need names on the wire.

**Saga state** lives in the in-memory store, so it's lost when the demo stops. See the [sagas guide](../../src/Late4dTrain.Route66.Sagas/README.md) for durable stores.

## The logs

Each line ends with Route66's scope for the message being handled: its `MessageType`, `MessageId` and `CorrelationId`, and, for one sent from a handler, its `CausationId`. In-process messages are handled inside the handler that sent them, so a line shows the whole chain, `OrderDinner` → `DinnerOrdered` → `CookDinner`:

```
info: …OrderDinnerHandler => MessageType:…OrderDinner MessageId:7f0a909b-… CorrelationId:table-7 Taking an order for Ramen, for 1.
info: …CookDinnerHandler  => …OrderDinner … => …DinnerOrdered … CausationId:7f0a909b-… => …CookDinner … Cooking Ramen; it'll be ready in 00:00:03.
```

To see each message Route66 handles, schedules and cancels, turn its logs up to Debug:

```sh
dotnet run --project demo/inprocess/Route66.Demo.InProcess -- --Logging:LogLevel:Late4dTrain.Route66=Debug
```
