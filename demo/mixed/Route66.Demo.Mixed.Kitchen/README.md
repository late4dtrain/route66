# Kitchen worker

The kitchen uses only Azure Service Bus. Set `ConnectionStrings__ServiceBus` as shown in [the setup guide](../README.md#what-you-need) and run `dotnet run --project demo/mixed/Route66.Demo.Mixed.Kitchen` from the repository root. [Program.cs](Program.cs) configures both receive queues and the outgoing topic with `EnsureCreated`.

- [OrderDinnerHandler](Handlers/OrderDinnerHandler.cs) receives `OrderDinner` from `kitchen-orders`. It uses a portion immediately and schedules `DinnerIsReady` on `kitchen-events` for five seconds later.
- [GetDishesHandler](Handlers/GetDishesHandler.cs) answers queries from `kitchen-queries` with the portions left. The API supplies the session-enabled answer queue. Call `GET /menu/dishes` on the API to check the result.

[The in-memory larder](DataStores/InMemoryLarderDataStore.cs) starts with 10 portions of risotto, 8 lasagne and 12 ramen. Only a known dish with stock decrements the count. The demo still sends the ready event for unknown or sold-out dishes. Restarting resets the stock and one-hour cache of handled source and ID pairs.
