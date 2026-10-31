using System.Collections.Concurrent;
using Route66.Demo.ServiceBus.Api;

namespace Route66.Demo.ServiceBus.Api.DataStores;

// Replace this registration with a database-backed IDinnerDataStore when the application needs persistent data.
public sealed class InMemoryDinnerDataStore : IDinnerDataStore
{
    private readonly ConcurrentDictionary<Guid, DinnerView> _dinners = new();

    public DinnerView? Find(Guid dinnerId)
    {
        return _dinners.GetValueOrDefault(dinnerId);
    }

    public void Ordered(Guid dinnerId, string dish)
    {
        _dinners[dinnerId] = new DinnerView(dinnerId, dish, "ordered", DateTimeOffset.UtcNow, null);
    }

    // A dinner ordered before this API last started is gone from memory, so there's nothing to mark; throwing would only
    // have the broker deliver the event again and again.
    public void Ready(Guid dinnerId)
    {
        while (_dinners.TryGetValue(dinnerId, out var dinner)
               && !_dinners.TryUpdate(dinnerId, dinner with { Status = "ready", ReadyAt = DateTimeOffset.UtcNow },
                   dinner))
        {
        }
    }
}