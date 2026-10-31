using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Sagas;
using Microsoft.AspNetCore.Mvc;
using Route66.Demo.InProcess.Messages;
using Route66.Demo.InProcess.Sagas;

namespace Route66.Demo.InProcess.Controllers;

[ApiController]
[Route("dinners")]
public sealed class DinnersController(
    ICommandRouter commands,
    IQueryRouter queries,
    IEventRouter events,
    ISagaStateStore sagaStateStore) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Order([FromBody] OrderRequest order, CancellationToken cancellationToken)
    {
        var dinnerId = Guid.NewGuid();
        await commands.SendAsync(new OrderDinner(dinnerId, order.Dish, order.Guests), cancellationToken);

        return Accepted($"/dinners/{dinnerId}", new { dinnerId });
    }

    [HttpGet("{dinnerId:guid}")]
    public async Task<IActionResult> Get(Guid dinnerId, CancellationToken cancellationToken)
    {
        var dinner = await queries.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId), cancellationToken);
        return dinner is null ? NotFound() : Ok(dinner);
    }

    [HttpPost("{dinnerId:guid}/serve")]
    public async Task<IActionResult> Serve(Guid dinnerId, [FromQuery] int? inSeconds,
        CancellationToken cancellationToken)
    {
        var scheduled = await commands.ScheduleSendAsync(new ServeDinner(dinnerId),
            TimeSpan.FromSeconds(inSeconds ?? 5), cancellationToken);
        return Accepted(new { scheduledMessageId = scheduled.Id, deliverAt = scheduled.DeliverAt });
    }

    [HttpDelete("{dinnerId:guid}/serve/{scheduledMessageId}")]
    public async Task<IActionResult> CancelServe(string scheduledMessageId, CancellationToken cancellationToken) =>
        await commands.CancelScheduledSendAsync<ServeDinner>(scheduledMessageId, cancellationToken)
            ? NoContent()
            : Conflict(new { error = "Too late to cancel: it has been served already, or was never scheduled." });

    [HttpPost("{dinnerId:guid}/reviews")]
    public async Task<IActionResult> Review(Guid dinnerId, [FromBody] ReviewRequest review,
        CancellationToken cancellationToken)
    {
        await events.PublishAsync(new DinnerReviewed(dinnerId, review.Stars, review.Comment), cancellationToken);
        return Accepted();
    }

    // The saga state is a demo's view into the saga store, not something an API would usually offer.
    [HttpGet("{dinnerId:guid}/saga")]
    public async Task<IActionResult> GetSaga(Guid dinnerId, CancellationToken cancellationToken)
    {
        var saga = await sagaStateStore.FindAsync(DinnerSaga.Name, dinnerId.ToString(), cancellationToken);
        return saga is { State: { } state }
            ? Content(state, "application/json")
            : NotFound(new
                { error = "No dinner saga is running for it: it was never ordered, or it has been served." });
    }
}

public sealed record OrderRequest(string Dish, int Guests);

public sealed record ReviewRequest(int Stars, string Comment);
