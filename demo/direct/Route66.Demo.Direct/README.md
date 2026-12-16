# Direct dinner API

This ASP.NET Core project contains the entire [Direct demo](../README.md). Run `dotnet run --project demo/direct/Route66.Demo.Direct` from the repository root with the .NET 10 SDK. Open [the request collection](Route66.Demo.Direct.http) for port 5066.

## Following the code

- [Program.cs](Program.cs) registers each outgoing route and its corresponding receive route. `CheckOnDinner` uses a bare `Receive<CheckOnDinner>()` because `UseSagas` supplies its handler.
- [DinnerSaga](Sagas/DinnerSaga.cs) stores the dish, status, check count and reminder ID under the saga name `dinner` and the dinner ID. It schedules a check immediately and sends `CookDinner` after saving the step.
- [DinnerBoardProjection](Handlers/DinnerBoardProjection.cs) builds the separate [dinner view](Messages/Queries.cs). The view survives completion so the guest can still leave a review.

## Which ID to use

| Identifier | Purpose |
|---|---|
| `dinnerId` from the order | Look up the dinner and active saga in [DinnersController](Controllers/DinnersController.cs). |
| `scheduledMessageId` from the serve request | Withdraw this particular serve with HTTP DELETE before it runs. |
| `ScheduledCheckId` in the saga | The saga uses this internally to withdraw the next reminder when dinner is served. |

All three types of data live in process memory. For the expected HTTP responses, see [the walkthrough](../README.md#trying-it).
