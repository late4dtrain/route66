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

## Optional ticket copies

The [PostgreSQL inbox walkthrough](../README.md#optional-postgresql-inbox) enables an extra route at build time. The default app excludes its source files and database provider.

- [TicketDemo](Tickets/TicketDemo.cs) selects only `RecordTicketCopy` for the inbox. All other handlers and saga state remain in memory.
- [RecordTicketCopyHandler](Tickets/RecordTicketCopyHandler.cs) enlists a counter increment in the receipt transaction using the scoped session's connection and transaction.
- [TicketCopiesController](Tickets/TicketCopiesController.cs) derives a stable Direct message ID from the dinner and request IDs. It reads the committed count on a separate connection after dispatch, so a retry can return the existing count.
