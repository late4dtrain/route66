using System;
using System.Threading;

namespace Late4dTrain.Route66.Sagas;

// Direct dispatch runs inline, possibly through other handlers or sagas before returning to this one.
// Track just the deliveries on this call chain. Independent consumers still use the store's version checks.
internal sealed class OutboxDelivery : IDisposable
{
    private static readonly AsyncLocal<OutboxDelivery?> Current = new();

    private readonly OutboxDelivery? _parent = Current.Value;
    private readonly string _sagaName;
    private readonly string _sagaKey;
    private volatile ISagaStateStore? _store;
    private volatile bool _reentered;

    public OutboxDelivery(ISagaStateStore store, string sagaName, string sagaKey)
    {
        _store = store;
        _sagaName = sagaName;
        _sagaKey = sagaKey;
        Current.Value = this;
    }

    public bool WasReentered => _reentered;

    public static bool TryJoin(ISagaStateStore store, string sagaName, string sagaKey)
    {
        for (var delivery = Current.Value; delivery is not null; delivery = delivery._parent)
        {
            if (ReferenceEquals(delivery._store, store) && delivery._sagaName == sagaName && delivery._sagaKey == sagaKey)
            {
                delivery._reentered = true;
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        // A scheduled handler may have captured the execution context and run after this delivery finished.
        _store = null;
        Current.Value = _parent;
    }
}
