# Azure Service Bus dinner contracts

[Messages.cs](Messages.cs) defines the broker messages shared by the [API](../Route66.Demo.ServiceBus.Api/README.md) and [kitchen](../Route66.Demo.ServiceBus.Kitchen/README.md). Both projects reference this library, so it needs no separate process or configuration.

| Type | Fields | CloudEvents type |
|---|---|---|
| `OrderDinner` command | `DinnerId`, `Dish`, `Guests` | `com.late4dtrain.dinners.order_dinner` |
| `ChaseDinner` command | `DinnerId` | `com.late4dtrain.dinners.chase_dinner` |
| `DinnerIsReady` event | `DinnerId`, `Dish`, `Version = 1` | `com.late4dtrain.dinners.dinner_is_ready` |

The event has an explicit wire name. The [API subscribers](../Route66.Demo.ServiceBus.Api/DinnerSubscriptions.cs) also accept that name with a `.v1` suffix.

The [configuration example](../README.md#two-ways-to-set-it-up) uses those exact names to find routes. If you rename a type or change the prefix, check both applications' settings and any messages already on the broker. The local [GetDinner query and view](../Route66.Demo.ServiceBus.Api/Dinner.cs) stay in the API.
