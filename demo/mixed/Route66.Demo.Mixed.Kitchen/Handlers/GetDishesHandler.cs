using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Kitchen.DataStores;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Kitchen.Handlers;

// Answers GetDishes from this process's larder, which the front of house can't see any other way.
public sealed class GetDishesHandler(ILarderDataStore larder, ILogger<GetDishesHandler> logger)
    : IQueryHandler<GetDishes, IReadOnlyList<Dish>>
{
    public Task<IReadOnlyList<Dish>> HandleAsync(IQueryContext<GetDishes> context,
        CancellationToken cancellationToken = default)
    {
        var dishes = larder.Dishes();
        logger.LogInformation("Telling the front of house about {Count} dishes.", dishes.Count);

        return Task.FromResult(dishes);
    }
}