# RabbitMQ dinner contracts

[Messages.cs](Messages.cs) is a class library shared by the [API](../Route66.Demo.RabbitMq.Api/README.md) and [kitchen](../Route66.Demo.RabbitMq.Kitchen/README.md). The two hosts supply the prefix `com.late4dtrain.dinners` and configure broker routes. The library needs no broker configuration of its own.

| Message | CloudEvents type suffix | Route in this demo |
|---|---|---|
| `OrderDinner(DinnerId, Dish, Guests)` | `order_dinner` | Command to `order-dinner` |
| `ChaseDinner(DinnerId)` | `chase_dinner` | Scheduled command to `chase-dinner` |
| `DinnerIsReady(DinnerId, Dish, Version = 1)` | `dinner_is_ready` | Event to `dinner-events` with key `dinner.ready` |

RabbitMQ uses `dinner.ready` to select the [three queues](../README.md). Route66 uses the explicit wire name `com.late4dtrain.dinners.dinner_is_ready`. The [API subscribers](../Route66.Demo.RabbitMq.Api/DinnerSubscriptions.cs) also accept this name with a `.v1` suffix. The API's [Direct query](../Route66.Demo.RabbitMq.Api/Dinner.cs) stays local.
