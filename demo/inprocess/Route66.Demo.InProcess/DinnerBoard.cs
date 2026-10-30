using System.Collections.Concurrent;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess;

// The dinners and where each one is, as the event handlers record them; GetDinner reads it. In memory, for the demo.
public sealed class DinnerBoard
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
        _dinners.AddOrUpdate(dinnerId, _ => throw new InvalidOperationException($"Dinner {dinnerId} was never ordered."), (_, dinner) => change(dinner));
    }
}
