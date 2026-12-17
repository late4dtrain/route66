using System.ComponentModel.DataAnnotations;
using Late4dTrain.Route66.Abstractions.Routers;
using Microsoft.AspNetCore.Mvc;
using Route66.Demo.ServiceBus.Api.DataStores;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Api.Controllers;

[ApiController]
[Route("dinners")]
public sealed class DinnersController(ICommandRouter commands, IQueryRouter queries, IDinnerDataStore dinnerDataStore)
    : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Order([FromBody] OrderRequest order, CancellationToken cancellationToken)
    {
        var dinnerId = Guid.NewGuid();
        dinnerDataStore.Ordered(dinnerId, order.Dish);
        await commands.SendAsync(new OrderDinner(dinnerId, order.Dish, order.Guests), cancellationToken);
        return Accepted($"/dinners/{dinnerId}", new { dinnerId });
    }

    [HttpGet("{dinnerId:guid}")]
    public async Task<IActionResult> Get(Guid dinnerId, CancellationToken cancellationToken)
    {
        var dinner = await queries.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId), cancellationToken);
        return dinner is null ? NotFound() : Ok(dinner);
    }

    // Service Bus holds ChaseDinner and enqueues it later. Its sequence number cancels it until then.
    [HttpPost("{dinnerId:guid}/chase")]
    public async Task<IActionResult> Chase(Guid dinnerId, [FromQuery] int? inSeconds,
        CancellationToken cancellationToken)
    {
        var scheduled = await commands.ScheduleSendAsync(new ChaseDinner(dinnerId),
            TimeSpan.FromSeconds(inSeconds ?? 30), cancellationToken);
        return Accepted(new { scheduledMessageId = scheduled.Id, deliverAt = scheduled.DeliverAt });
    }

    [HttpDelete("chases/{scheduledMessageId}")]
    public async Task<IActionResult> CancelChase(string scheduledMessageId, CancellationToken cancellationToken) =>
        await commands.CancelScheduledSendAsync<ChaseDinner>(scheduledMessageId, cancellationToken)
            ? NoContent()
            : Conflict(
                new { error = "Too late to cancel: Service Bus has enqueued it already, or never scheduled it." });
}

public sealed record OrderRequest([Required] string Dish, int Guests);
