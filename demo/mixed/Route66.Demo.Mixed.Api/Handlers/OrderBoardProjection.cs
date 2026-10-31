using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Api;
using Route66.Demo.Mixed.Api.DataStores;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api.Handlers;

// Keeps the board up to date from events arriving in-process, from RabbitMQ, and from Service Bus. To a handler,
// they're all the same.
public sealed class OrderBoardProjection(IOrderDataStore orders) :
    IEventHandler<OrderTaken>,
    IEventHandler<DrinksAreReady>,
    IEventHandler<DinnerIsReady>,
    IEventHandler<TableServed>
{
    public Task HandleAsync(IMessageContext<OrderTaken> context, CancellationToken cancellationToken = default)
    {
        orders.Taken(context.Message);
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DrinksAreReady> context, CancellationToken cancellationToken = default)
    {
        orders.Change(context.Message.OrderId, order => order with { DrinksReadyAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        orders.Change(context.Message.OrderId, order => order with { DinnerReadyAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<TableServed> context, CancellationToken cancellationToken = default)
    {
        orders.Change(context.Message.OrderId, order => order with { Status = "served" });
        return Task.CompletedTask;
    }
}