using System.Collections.Concurrent;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.DataStores;

// Replace this registration with a database-backed IDinnerDataStore when the application needs persistent data.
public sealed class InMemoryDinnerDataStore : IDinnerDataStore
{
    private readonly ConcurrentDictionary<Guid, DinnerView> _dinners = new();

    public DinnerView? Find(Guid dinnerId)
    {
        return _dinners.GetValueOrDefault(dinnerId);
    }

    public void Ordered(Guid dinnerId, string dish, int guests)
    {
        _dinners[dinnerId] = new DinnerView(dinnerId, dish, guests, "ordered", DateTimeOffset.UtcNow, null, null, null);
    }

    public void Change(Guid dinnerId, Func<DinnerView, DinnerView> change)
    {
        _dinners.AddOrUpdate(dinnerId,
            _ => throw new InvalidOperationException($"Dinner {dinnerId} was never ordered."),
            (_, dinner) => change(dinner));
    }
}