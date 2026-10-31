using System.Collections.Concurrent;
using Route66.Demo.Mixed.Api;

namespace Route66.Demo.Mixed.Api.DataStores;

// Replace this registration with a database-backed IOrderDataStore when the application needs persistent data.
public sealed class InMemoryOrderDataStore : IOrderDataStore
{
    private readonly ConcurrentDictionary<Guid, OrderView> _orders = new();

    public OrderView? Find(Guid orderId)
    {
        return _orders.GetValueOrDefault(orderId);
    }

    public void Taken(OrderTaken order)
    {
        _orders[order.OrderId] =
            new OrderView(order.OrderId, order.Table, order.Dish, order.Drink, "ordered", null, null);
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