using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Querying;
using Microsoft.AspNetCore.Mvc;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api.Controllers;

[ApiController]
[Route("menu")]
public sealed class MenuController(IQueryRouter queries) : ControllerBase
{
    [HttpGet("dishes")]
    public Task<IActionResult> GetDishes(CancellationToken cancellationToken) =>
        Ask(() => queries.QueryAsync<GetDishes, IReadOnlyList<Dish>>(new GetDishes(), cancellationToken));

    [HttpGet("drinks")]
    public Task<IActionResult> GetDrinks(CancellationToken cancellationToken) =>
        Ask(() => queries.QueryAsync<GetDrinks, IReadOnlyList<Drink>>(new GetDrinks(), cancellationToken));

    [HttpGet]
    public Task<IActionResult> GetMenu(CancellationToken cancellationToken) => Ask(async () =>
    {
        var dishes = queries.QueryAsync<GetDishes, IReadOnlyList<Dish>>(new GetDishes(), cancellationToken);
        var drinks = queries.QueryAsync<GetDrinks, IReadOnlyList<Drink>>(new GetDrinks(), cancellationToken);
        return new { dishes = await dishes, drinks = await drinks };
    });

    // No answer in time, or a failure in the application that answers, is the other application's problem: 504 or 502.
    private async Task<IActionResult> Ask<TAnswer>(Func<Task<TAnswer>> ask)
    {
        try
        {
            return Ok(await ask());
        }
        catch (QueryTimeoutException exception)
        {
            return Problem(exception.Message, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (QueryFailedException exception)
        {
            return Problem(exception.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}