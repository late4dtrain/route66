using System.Collections.Concurrent;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Api;

// The messages that never leave the API: routed in-process.
public sealed record TakeOrder(Guid OrderId, int Table, string Dish, string Drink) : ICommand;

public sealed record OrderTaken(Guid OrderId, int Table, string Dish, string Drink) : IEvent;

public sealed record TableServed(Guid OrderId) : IEvent;

public sealed record GetOrder(Guid OrderId) : IQuery<OrderView?>;

public sealed record OrderView(
    Guid OrderId,
    int Table,
    string Dish,
    string Drink,
    string Status,
    DateTimeOffset? DrinksReadyAt,
    DateTimeOffset? DinnerReadyAt);

// Takes the order and announces it; the table saga starts from the announcement.
public sealed class TakeOrderHandler(ILogger<TakeOrderHandler> logger) : ICommandHandler<TakeOrder>
{
    public async Task HandleAsync(IMessageContext<TakeOrder> context, CancellationToken cancellationToken = default)
    {
        var order = context.Message;
        logger.LogInformation("Table {Table} orders {Drink} and {Dish}.", order.Table, order.Drink, order.Dish);

        await context.PublishAsync(new OrderTaken(order.OrderId, order.Table, order.Dish, order.Drink), cancellationToken);
    }
}

// The orders and where each one is. In memory, for the demo.
public sealed class OrderBoard
{
    private readonly ConcurrentDictionary<Guid, OrderView> _orders = new();

    public OrderView? Find(Guid orderId)
    {
        return _orders.GetValueOrDefault(orderId);
    }

    public void Taken(OrderTaken order)
    {
        _orders[order.OrderId] = new OrderView(order.OrderId, order.Table, order.Dish, order.Drink, "ordered", null, null);
    }

    // An order taken before this API last started is gone from memory, so there's nothing to change; throwing would only
    // have the broker deliver the event again and again.
    public void Change(Guid orderId, Func<OrderView, OrderView> change)
    {
        while (_orders.TryGetValue(orderId, out var order) && !_orders.TryUpdate(orderId, change(order), order))
        {
        }
    }
}

// Keeps the board up to date from events arriving three ways: in-process, from RabbitMQ, and from Service Bus. To a
// handler, they're all the same.
public sealed class OrderBoardProjection(OrderBoard board) :
    IEventHandler<OrderTaken>,
    IEventHandler<DrinksAreReady>,
    IEventHandler<DinnerIsReady>,
    IEventHandler<TableServed>
{
    public Task HandleAsync(IMessageContext<OrderTaken> context, CancellationToken cancellationToken = default)
    {
        board.Taken(context.Message);
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DrinksAreReady> context, CancellationToken cancellationToken = default)
    {
        board.Change(context.Message.OrderId, order => order with { DrinksReadyAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        board.Change(context.Message.OrderId, order => order with { DinnerReadyAt = DateTimeOffset.UtcNow });
        return Task.CompletedTask;
    }

    public Task HandleAsync(IMessageContext<TableServed> context, CancellationToken cancellationToken = default)
    {
        board.Change(context.Message.OrderId, order => order with { Status = "served" });
        return Task.CompletedTask;
    }
}

public sealed class GetOrderHandler(OrderBoard board) : IQueryHandler<GetOrder, OrderView?>
{
    public Task<OrderView?> HandleAsync(IQueryContext<GetOrder> context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(board.Find(context.Query.OrderId));
    }
}
