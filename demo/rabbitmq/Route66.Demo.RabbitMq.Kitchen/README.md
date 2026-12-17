# RabbitMQ kitchen

This .NET worker reads `ConnectionStrings:RabbitMq` and starts its receive loops when the host starts. Launch it after the [demo broker](../README.md#running-it) and before the API. It has no HTTP endpoints.

## Tracing an order

1. [OrderDinnerHandler](Handlers/OrderDinnerHandler.cs) receives the command from `order-dinner` and schedules `DinnerIsReady` five seconds ahead. RabbitMQ routes it through `dinner-events` under `dinner.ready` at scheduling time.
2. [DinnerIsReadyHandler](Handlers/DinnerIsReadyHandler.cs) consumes the kitchen's copy from `kitchen-dinner-events`. The API has two [independent queues](../../README.md#one-event-two-independent-subscribers). The kitchen's publish route supplies enough information for `EnsureCreated` to infer this binding.
3. An optional `ChaseDinner` arrives through `chase-dinner`. [ChaseDinnerHandler](Handlers/ChaseDinnerHandler.cs) logs a warning even if dinner was already ready.

[Program.cs](Program.cs) sets `MaxConcurrentMessages` to four and tracks successfully handled messages by CloudEvents source and ID for one hour. This demo cache is local to the worker and resets on restart.
