# Mixed restaurant contracts

[Messages.cs](Messages.cs) is the shared library for the [API](../Route66.Demo.Mixed.Api/README.md), [kitchen](../Route66.Demo.Mixed.Kitchen/README.md) and [bar](../Route66.Demo.Mixed.Bar/README.md). Each host references it directly and supplies the message type prefix `com.late4dtrain.restaurant`. There is no separate host to launch.

| Worker | Command from API | Ready event to API | Query and answer |
|---|---|---|---|
| Kitchen over Service Bus | `OrderDinner(OrderId, Dish)` | `DinnerIsReady(OrderId, Dish)` | `GetDishes` → `IReadOnlyList<Dish>` with names and portions left |
| Bar over RabbitMQ | `OrderDrinks(OrderId, Drink)` | `DrinksAreReady(OrderId, Drink)` | `GetDrinks` → `IReadOnlyList<Drink>` with names and counts poured |

The two order paths carry the same `OrderId` so the [table saga](../Route66.Demo.Mixed.Api/Sagas/TableSaga.cs) can correlate either event to the right order. Queue names, exchange bindings and answer routes belong in the [hosts' registration code](../README.md#the-code). Direct commands, events and queries live in the API's [Orders.cs](../Route66.Demo.Mixed.Api/Orders.cs).
