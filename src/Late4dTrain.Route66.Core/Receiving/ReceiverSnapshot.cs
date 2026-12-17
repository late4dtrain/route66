namespace Late4dTrain.Route66.Receiving;

/// <summary>The local receiver lifecycle, independent of delivery or queue activity.</summary>
public enum ReceiverState
{
    Stopped,
    Starting,
    Active,
    Paused,
    Recovering,
    Faulted,
    Stopping
}

/// <summary>A bounded reason for a lifecycle transition. Never contains broker error text.</summary>
public enum ReceiverCause
{
    None,
    Pressure,
    InvalidHandler,
    ConsumerCancelled,
    ChannelShutdown,
    StartFailed,
    RecoveryFailed,
    RetirementFailed,
    ReceiveFailed
}

/// <summary>An immutable observation of a single configured broker endpoint.</summary>
public sealed class ReceiverSnapshot
{
    public ReceiverSnapshot(string endpoint, ReceiverState state, DateTimeOffset changedAtUtc, ReceiverCause cause)
    {
        Endpoint = endpoint;
        State = state;
        ChangedAtUtc = changedAtUtc.ToUniversalTime();
        Cause = cause;
    }

    public string Endpoint { get; }
    public ReceiverState State { get; }
    public DateTimeOffset ChangedAtUtc { get; }
    public ReceiverCause Cause { get; }
}
