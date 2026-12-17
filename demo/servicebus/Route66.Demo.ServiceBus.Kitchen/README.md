# Azure Service Bus kitchen

Run this worker first using the [Service Bus walkthrough](../README.md#running-it). The default profile reads `ConnectionStrings__ServiceBus`. The [appsettings profile](../README.md#two-ways-to-set-it-up) reads `Route66__AzureServiceBus__ConnectionString`. Use the same namespace as the [API](../Route66.Demo.ServiceBus.Api/README.md).

## Received messages

| Source | Handler | Observable result |
|---|---|---|
| `order-dinner` queue | [OrderDinnerHandler](Handlers/OrderDinnerHandler.cs) | Schedules `DinnerIsReady` on the `dinner-events` topic for five seconds later. |
| `chase-dinner` queue | [ChaseDinnerHandler](Handlers/ChaseDinnerHandler.cs) | Logs the dinner ID at Warning level when a chase becomes due. |
| `kitchen` subscription on `dinner-events` | [DinnerIsReadyHandler](Handlers/DinnerIsReadyHandler.cs) | Logs that the station is clear. The API receives two [independent copies](../../README.md#one-event-two-independent-subscribers). |

[Route66Setup.cs](Route66Setup.cs) and [appsettings.json](appsettings.json) both set `MaxConcurrentMessages` to four. [Program.cs](Program.cs) supplies an in-memory distributed cache that tracks each handled message by its CloudEvents source and ID for one hour. A restart clears that history, and separate worker processes each have their own cache.
