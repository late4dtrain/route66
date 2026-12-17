using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Diagnostics;

namespace Route66.Demo.Mixed.Api.DataStores;

// Replace this registration with a database-backed IOrderDataStore when the application needs persistent data.
public sealed class InMemoryOrderDataStore(Route66Metrics metrics) : IOrderDataStore
{
    private sealed record Entry(OrderView View, long Started);
    private readonly ConcurrentDictionary<Guid, Entry> _orders = new();
    private readonly Histogram<double> _duration = metrics.Meter.CreateHistogram<double>(
        "demo.order.duration", "s", "Time from taking an order until the board first shows it served.");

    public OrderView? Find(Guid orderId)
    {
        return _orders.GetValueOrDefault(orderId)?.View;
    }

    public void Taken(OrderTaken order)
    {
        var view = new OrderView(order.OrderId, order.Table, order.Dish, order.Drink, "ordered", null, null);
        _orders.TryAdd(order.OrderId, new Entry(view, Stopwatch.GetTimestamp()));
    }

    // An order taken before this API last started is gone from memory, so there's nothing to change; throwing would only
    // have the broker deliver the event again and again.
    public void Change(Guid orderId, Func<OrderView, OrderView> change)
    {
        while (_orders.TryGetValue(orderId, out var order))
        {
            var updated = change(order.View);
            if (!_orders.TryUpdate(orderId, order with { View = updated }, order)) continue;
            if (order.View.Status != "served" && updated.Status == "served")
                _duration.Record(Stopwatch.GetElapsedTime(order.Started).TotalSeconds);
            return;
        }
    }
}
