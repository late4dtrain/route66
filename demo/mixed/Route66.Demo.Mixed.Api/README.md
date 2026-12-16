# Front-of-house API

Run the [mixed demo](../README.md#running-it) on port 5069 with both workers. [Program.cs](Program.cs) uses `ConnectionStrings:ServiceBus` and `ConnectionStrings:RabbitMq`. Only this host needs both brokers. Try the [HTTP collection](Route66.Demo.Mixed.Api.http) after startup.

## Where state lives

[OrdersController](Controllers/OrdersController.cs) accepts an order and returns its `orderId`. Two models track it independently.

| Endpoint | Data source | After serving |
|---|---|---|
| `GET /orders/{id}` | The Direct `GetOrder` query reads the [board projection](Handlers/OrderBoardProjection.cs). | Returns `served` and both ready timestamps. |
| `GET /orders/{id}/saga` | Reads the active [TableSagaState](Sagas/TableSagaState.cs) under name `table` and key `OrderId`. | Returns 404 once the saga clears its state. |

[TableSaga](Sagas/TableSaga.cs) maps `OrderTaken` as its start message. Both `DrinksAreReady` and `DinnerIsReady` call the same helper after updating their respective flags. Once both flags are set, the saga publishes `TableServed` and calls `context.Finish()`. See [how to reverse the usual arrival order](../README.md#testing-arrival-order-and-timeouts).

## Querying workers

[MenuController](Controllers/MenuController.cs) runs `GetDishes` over Service Bus and `GetDrinks` over RabbitMQ. The combined `/menu` request starts both queries before awaiting results. Each query has a five-second timeout. HTTP 504 indicates a timeout and 502 indicates a remote query failure. Use `/menu/dishes` or `/menu/drinks` to isolate the worker.
