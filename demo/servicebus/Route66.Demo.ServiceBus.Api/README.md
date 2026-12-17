# Azure Service Bus dinner API

This ASP.NET Core host serves `http://localhost:5067`. Follow the [namespace setup and launch instructions](../README.md#what-you-need) and open [the HTTP requests](Route66.Demo.ServiceBus.Api.http).

## Choosing a configuration

[Program.cs](Program.cs) selects one path in [Route66Setup.cs](Route66Setup.cs).

| Launch profile | Environment variable | Service Bus routes |
|---|---|---|
| `http` (default) | `ConnectionStrings__ServiceBus` | `AddRoute66InCode` uses the fluent API. |
| `appsettings` | `Route66__AzureServiceBus__ConnectionString` | `AddRoute66FromAppSettings` reads [appsettings.json](appsettings.json) and registers both keyed handlers in DI. |

Both profiles register the Direct query in code. In the configuration profile, `MessageTypeAssemblies` includes the [contracts assembly](../Route66.Demo.ServiceBus.Contracts/README.md) so Route66 can find command types that only the kitchen handles.

## Order and chase

[DinnersController](Controllers/DinnersController.cs) records `ordered` in memory and sends `OrderDinner`. The `api` subscription delivers `DinnerIsReady` to [the event handler](Handlers/DinnerIsReadyHandler.cs), which sets `ready` and `ReadyAt`. The Direct `GetDinner` query returns 404 when the ID is unknown, including after an API restart.

The `api-notifications` subscription delivers an independent copy to [NotifyDinnerReadyHandler](Handlers/NotifyDinnerReadyHandler.cs). Both setup paths share the [event contract, inbox and recovery policy](DinnerSubscriptions.cs). [Simulate a failure](../../README.md#one-event-two-independent-subscribers) to see the temporary recovery store retry just the board.

The chase endpoint schedules `ChaseDinner` for 30 seconds later by default. Use the returned `scheduledMessageId` for DELETE. It identifies a scheduled send on the chase queue. The dinner ID identifies the order on the board.
