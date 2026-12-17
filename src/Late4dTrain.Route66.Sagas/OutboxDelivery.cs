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
    private readonly string _owner;
    private readonly string? _endpoint;
    private readonly string _headId;
    private readonly string _receipt;
    private volatile ISagaStateStore? _store;
    private volatile bool _reentered;

    public OutboxDelivery(ISagaStateStore store, string sagaName, string sagaKey, SagaHistory history,
        string version, UnsentMessage head)
    {
        _store = store;
        _sagaName = sagaName;
        _sagaKey = sagaKey;
        _owner = history.Owner;
        _endpoint = history.Endpoint;
        _headId = head.MessageId;
        _receipt = head.InputReceipt;
        InstanceId = history.InstanceId;
        Version = version;
        Current.Value = this;
    }

    public bool WasReentered => _reentered;
    public string InstanceId { get; private set; }
    public string Version { get; private set; }

    // Only the conditional write of a joined step can advance the expected
    // version or transfer the batch to a new instance under this key.
    public void Transfer(string version, string instanceId)
    {
        Version = version;
        InstanceId = instanceId;
    }

    public static OutboxDelivery? TryJoin(ISagaStateStore store, string sagaName, string sagaKey,
        StoredSagaState? stored, SagaHistory history)
    {
        for (var delivery = Current.Value; delivery is not null; delivery = delivery._parent)
        {
            if (ReferenceEquals(delivery._store, store) && delivery._sagaName == sagaName && delivery._sagaKey == sagaKey)
            {
                // A concurrent checkpoint, quarantine or replacement invalidates the caller.
                // Never let an old Direct callback enter a different head's lifecycle.
                if (stored?.UnsentMessages is null || delivery.Version != stored.Version ||
                    delivery.InstanceId != history.InstanceId || delivery._owner != history.Owner || delivery._endpoint != history.Endpoint)
                {
                    throw new SagaConflictException(sagaName, sagaKey);
                }
                var head = UnsentMessages.Read(stored.UnsentMessages)[0];
                if (delivery._headId != head.MessageId || delivery._receipt != head.InputReceipt)
                {
                    throw new SagaConflictException(sagaName, sagaKey);
                }
                delivery._reentered = true;
                return delivery;
            }
        }

        return null;
    }

    public void Dispose()
    {
        // A scheduled handler may have captured the execution context and run after this delivery finished.
        _store = null;
        Current.Value = _parent;
    }
}
