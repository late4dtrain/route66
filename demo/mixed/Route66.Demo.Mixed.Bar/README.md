# Bar worker

The bar uses only RabbitMQ. Start the [demo broker](../README.md#what-you-need) and run `dotnet run --project demo/mixed/Route66.Demo.Mixed.Bar` from the repository root. [Program.cs](Program.cs) reads `ConnectionStrings:RabbitMq` and calls `EnsureCreated`.

- [OrderDrinksHandler](Handlers/OrderDrinksHandler.cs) receives `OrderDrinks` from `bar-orders` and increments the tally immediately. It schedules `DrinksAreReady` through the `bar-events` exchange with routing key `drinks.ready`. The API's bound quorum queue holds the event for two seconds.
- [GetDrinksHandler](Handlers/GetDrinksHandler.cs) answers `GetDrinks` from `bar-queries` using RabbitMQ direct reply-to. Use the API's `GET /menu/drinks` to read the tally.

[The in-memory tally](DataStores/InMemoryBarDataStore.cs) starts with zero Negronis, Spritzes and Lemonades. It also accepts new drink names. Restarting clears those counts and the one-hour cache of handled source and ID pairs. Use [the arrival-order exercise](../README.md#testing-arrival-order-and-timeouts) to see the API wait for the bar.
