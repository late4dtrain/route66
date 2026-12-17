using System.Collections.Concurrent;
using Late4dTrain.Route66.Messaging;

namespace Route66.Demo.ServiceBus.Api.DataStores;

// Replace this registration with a database-backed IDinnerDataStore when the application needs persistent data.
public sealed class InMemoryDinnerDataStore(IConfiguration configuration) : IDinnerDataStore
{
    private readonly ConcurrentDictionary<Guid, DinnerView> _dinners = new();
    private int _failBoardOnce = configuration.GetValue<bool>("Demo:FailBoardOnce") ? 1 : 0;

    public DinnerView? Find(Guid dinnerId)
    {
        return _dinners.GetValueOrDefault(dinnerId);
    }

    public void Ordered(Guid dinnerId, string dish)
    {
        _dinners[dinnerId] = new DinnerView(dinnerId, dish, "ordered", DateTimeOffset.UtcNow, null);
    }

    // Retry against the latest value when the other subscription updates the same dinner.
    public bool Ready(Guid dinnerId, long version)
    {
        while (_dinners.TryGetValue(dinnerId, out var dinner))
        {
            if (!EventOrder.Check(dinner.BoardVersion, version)) return false;
            if (Interlocked.Exchange(ref _failBoardOnce, 0) == 1)
                throw new IOException("Simulated order board outage. Notifications can still run.");
            var ready = dinner with { Status = "ready", BoardVersion = version, ReadyAt = DateTimeOffset.UtcNow };
            if (_dinners.TryUpdate(dinnerId, ready, dinner)) return true;
        }
        return false;
    }

    public bool Notify(Guid dinnerId)
    {
        while (_dinners.TryGetValue(dinnerId, out var dinner) && !dinner.Notified)
        {
            if (_dinners.TryUpdate(dinnerId, dinner with { Notified = true }, dinner)) return true;
        }
        return false;
    }
}
