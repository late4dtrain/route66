using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Api;
using Route66.Demo.ServiceBus.Api.DataStores;

namespace Route66.Demo.ServiceBus.Api.Handlers;

// Answers an in-process query beside the commands and events going over Service Bus.
public sealed class GetDinnerHandler(IDinnerDataStore dinners) : IQueryHandler<GetDinner, DinnerView?>
{
    public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(dinners.Find(context.Query.DinnerId));
    }
}