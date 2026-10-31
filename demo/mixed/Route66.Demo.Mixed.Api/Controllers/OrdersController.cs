using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Sagas;
using Microsoft.AspNetCore.Mvc;
using Route66.Demo.Mixed.Api.Sagas;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api.Controllers;

[ApiController]
[Route("orders")]
public sealed class OrdersController(ICommandRouter commands, IQueryRouter queries, ISagaStateStore sagaStateStore)
    : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> TakeOrder([FromBody] OrderRequest order, CancellationToken cancellationToken)
    {
        var orderId = Guid.NewGuid();
        await commands.SendAsync(new TakeOrder(orderId, order.Table, order.Dish, order.Drink), cancellationToken);
        return Accepted($"/orders/{orderId}", new { orderId });
    }

    [HttpGet("{orderId:guid}")]
    public async Task<IActionResult> Get(Guid orderId, CancellationToken cancellationToken)
    {
        var order = await queries.QueryAsync<GetOrder, OrderView?>(new GetOrder(orderId), cancellationToken);
        return order is null ? NotFound() : Ok(order);
    }

    // The table saga's stored state, while it waits.
    [HttpGet("{orderId:guid}/saga")]
    public async Task<IActionResult> GetSaga(Guid orderId, CancellationToken cancellationToken)
    {
        var saga = await sagaStateStore.FindAsync(TableSaga.Name, orderId.ToString(), cancellationToken);
        return saga is { State: { } state }
            ? Content(state, "application/json")
            : NotFound(new
                { error = "No table saga is running for it: it was never ordered, or the table has been served." });
    }
}

public sealed record OrderRequest(int Table, string Dish, string Drink);
