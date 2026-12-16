# RabbitMQ dinner contracts

[Messages.cs](Messages.cs) is a class library shared by the [API](../Route66.Demo.RabbitMq.Api/README.md) and [kitchen](../Route66.Demo.RabbitMq.Kitchen/README.md). The two hosts supply the prefix `com.late4dtrain.dinners` and configure broker routes. The library needs no broker configuration of its own.

| Message | CloudEvents type suffix | Route in this demo |
|---|---|---|
| `OrderDinner(DinnerId, Dish, Guests)` | `order_dinner` | Command to `order-dinner` |
| `ChaseDinner(DinnerId)` | `chase_dinner` | Scheduled command to `chase-dinner` |
| `DinnerIsReady(DinnerId, Dish)` | `dinner_is_ready` | Event to `dinner-events` with key `dinner.ready` |

For example, RabbitMQ uses `dinner.ready` to select the [two queues](../README.md) while Route66 uses `com.late4dtrain.dinners.dinner_is_ready` to identify the event type. The API's [Direct query](../Route66.Demo.RabbitMq.Api/Dinner.cs) stays local.
