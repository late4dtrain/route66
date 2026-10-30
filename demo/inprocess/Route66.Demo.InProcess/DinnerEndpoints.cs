using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Sagas;
using Route66.Demo.InProcess.Messages;
using Route66.Demo.InProcess.Sagas;

namespace Route66.Demo.InProcess;

public static class DinnerEndpoints
{
    public static void MapDinnerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var dinners = endpoints.MapGroup("/dinners");

        // A command: OrderDinnerHandler takes the order, and everything after follows from the events it publishes.
        dinners.MapPost("/", async (OrderRequest order, ICommandRouter router, CancellationToken cancellationToken) =>
        {
            var dinnerId = Guid.NewGuid();
            await router.SendAsync(new OrderDinner(dinnerId, order.Dish, order.Guests), cancellationToken);

            return Results.Accepted($"/dinners/{dinnerId}", new { dinnerId });
        });

        // A query, answered by GetDinnerHandler from the dinner board.
        dinners.MapGet("/{dinnerId:guid}", async (Guid dinnerId, IQueryRouter router, CancellationToken cancellationToken) =>
            await router.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId), cancellationToken) is { } dinner
                ? Results.Ok(dinner)
                : Results.NotFound());

        // A schedule: ServeDinner is sent later. Until then, its ID cancels it.
        dinners.MapPost("/{dinnerId:guid}/serve", async (Guid dinnerId, int? inSeconds, ICommandRouter router, CancellationToken cancellationToken) =>
        {
            var scheduled = await router.ScheduleSendAsync(new ServeDinner(dinnerId), TimeSpan.FromSeconds(inSeconds ?? 5), cancellationToken);

            return Results.Accepted(value: new { scheduledMessageId = scheduled.Id, deliverAt = scheduled.DeliverAt });
        });

        dinners.MapDelete("/{dinnerId:guid}/serve/{scheduledMessageId}", async (string scheduledMessageId, ICommandRouter router, CancellationToken cancellationToken) =>
            await router.CancelScheduledSendAsync<ServeDinner>(scheduledMessageId, cancellationToken)
                ? Results.NoContent()
                : Results.Conflict(new { error = "Too late to cancel: it has been served already, or was never scheduled." }));

        // An event: both DinnerBoardProjection and ChefHandler handle it.
        dinners.MapPost("/{dinnerId:guid}/reviews", async (Guid dinnerId, ReviewRequest review, IEventRouter router, CancellationToken cancellationToken) =>
        {
            await router.PublishAsync(new DinnerReviewed(dinnerId, review.Stars, review.Comment), cancellationToken);

            return Results.Accepted();
        });

        // The dinner saga's stored state, while it runs. A demo's view into the saga store, not something an API would offer.
        dinners.MapGet("/{dinnerId:guid}/saga", async (Guid dinnerId, ISagaStateStore store, CancellationToken cancellationToken) =>
            await store.FindAsync(DinnerSaga.Name, dinnerId.ToString(), cancellationToken) is { State: { } state }
                ? Results.Text(state, "application/json")
                : Results.NotFound(new { error = "No dinner saga is running for it: it was never ordered, or it has been served." }));
    }

    public sealed record OrderRequest(string Dish, int Guests);

    public sealed record ReviewRequest(int Stars, string Comment);
}
