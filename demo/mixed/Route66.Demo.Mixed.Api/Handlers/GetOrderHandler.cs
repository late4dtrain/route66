using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Api;
using Route66.Demo.Mixed.Api.DataStores;

namespace Route66.Demo.Mixed.Api.Handlers;

public sealed class GetOrderHandler(IOrderDataStore orders) : IQueryHandler<GetOrder, OrderView?>
{
    public Task<OrderView?> HandleAsync(IQueryContext<GetOrder> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(orders.Find(context.Query.OrderId));
    }
}