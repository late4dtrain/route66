using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Bar.DataStores;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Bar.Handlers;

// Answers GetDrinks from this process's tally, which the front of house can't see any other way.
public sealed class GetDrinksHandler(IBarDataStore tally, ILogger<GetDrinksHandler> logger)
    : IQueryHandler<GetDrinks, IReadOnlyList<Drink>>
{
    public Task<IReadOnlyList<Drink>> HandleAsync(IQueryContext<GetDrinks> context,
        CancellationToken cancellationToken = default)
    {
        var drinks = tally.Drinks();
        logger.LogInformation("Telling the front of house about {Count} drinks.", drinks.Count);

        return Task.FromResult(drinks);
    }
}