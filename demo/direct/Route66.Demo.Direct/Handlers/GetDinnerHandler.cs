using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Direct.DataStores;
using Route66.Demo.Direct.Messages;

namespace Route66.Demo.Direct.Handlers;

public sealed class GetDinnerHandler(IDinnerDataStore dinners) : IQueryHandler<GetDinner, DinnerView?>
{
    public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(dinners.Find(context.Query.DinnerId));
    }
}