# Azure Service Bus dinner contracts

[Messages.cs](Messages.cs) defines the broker messages shared by the [API](../Route66.Demo.ServiceBus.Api/README.md) and [kitchen](../Route66.Demo.ServiceBus.Kitchen/README.md). Both projects reference this library, so it needs no separate process or configuration.

| Type | Fields | CloudEvents type |
|---|---|---|
| `OrderDinner` command | `DinnerId`, `Dish`, `Guests` | `com.late4dtrain.dinners.order_dinner` |
| `ChaseDinner` command | `DinnerId` | `com.late4dtrain.dinners.chase_dinner` |
| `DinnerIsReady` event | `DinnerId`, `Dish` | `com.late4dtrain.dinners.dinner_is_ready` |

The [configuration example](../README.md#two-ways-to-set-it-up) uses those exact names to find routes. If you rename a type or change the prefix, check both applications' settings and any messages already on the broker. The local [GetDinner query and view](../Route66.Demo.ServiceBus.Api/Dinner.cs) stay in the API.
