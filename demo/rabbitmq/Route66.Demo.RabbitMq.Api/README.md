# RabbitMQ dinner API

Run the [RabbitMQ walkthrough](../README.md#running-it) to start the broker and kitchen, then this ASP.NET Core API on port 5068. [Program.cs](Program.cs) reads `ConnectionStrings:RabbitMq` from configuration. The demo defaults match [compose.yaml](../compose.yaml).

## Routes

| Request or delivery | What the API does |
|---|---|
| `POST /dinners` | Saves an order in memory, sends `OrderDinner` to `order-dinner` and returns HTTP 202 with `dinnerId`. |
| `DinnerIsReady` from `api-dinner-events` | [DinnerIsReadyHandler](Handlers/DinnerIsReadyHandler.cs) sets the status and ready timestamp. `BoundTo` supplies the exchange and routing key because the API only receives this event. |
| `DinnerIsReady` from `api-dinner-notifications` | [NotifyDinnerReadyHandler](Handlers/NotifyDinnerReadyHandler.cs) independently records a simulated notification. |
| `GET /dinners/{id}` | Runs [GetDinner](Dinner.cs) through Direct against the local board. Unknown IDs and orders from before a restart return 404. |
| `POST /dinners/{id}/chase` | Schedules a kitchen reminder for `inSeconds` seconds later, defaulting to 30. Returns the message ID and delivery time. |
| `DELETE /dinners/chases/{scheduledMessageId}` | Returns 409 because this transport cannot recall a queued reminder. |

See [DinnersController](Controllers/DinnersController.cs) for response bodies and [the HTTP collection](Route66.Demo.RabbitMq.Api.http) to exercise each endpoint.

[DinnerSubscriptions](DinnerSubscriptions.cs) registers one inbox receipt per logical subscriber and validates the event before either callback. [Simulate a failure](../../README.md#one-event-two-independent-subscribers) to see the temporary recovery store retry just the board.
