using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Api;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api.Handlers;

// Takes the order and announces it; the table saga starts from the announcement.
public sealed class TakeOrderHandler(ILogger<TakeOrderHandler> logger) : ICommandHandler<TakeOrder>
{
    public async Task HandleAsync(IMessageContext<TakeOrder> context, CancellationToken cancellationToken = default)
    {
        var order = context.Message;
        logger.LogInformation("Table {Table} orders {Drink} and {Dish}.", order.Table, order.Drink, order.Dish);

        await context.PublishAsync(new OrderTaken(order.OrderId, order.Table, order.Dish, order.Drink),
            cancellationToken);
    }
}