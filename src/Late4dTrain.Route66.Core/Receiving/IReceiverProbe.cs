namespace Late4dTrain.Route66.Receiving;

/// <summary>Local state only. Reading a probe never connects to a broker or changes intake.</summary>
public interface IReceiverProbe
{
    /// <summary>Configured event or recovery endpoint. Assign a monitoring alias to an unnamed receiver.</summary>
    string? EndpointId { get; }
    ReceiverSnapshot Snapshot { get; }
    /// <summary>Callbacks in progress, including settlement.</summary>
    int ActiveCallbacks { get; }
}

/// <summary>Optional local evidence that the receiver can still take messages while its processor runs.</summary>
public interface IReceivePathProbe : IReceiverProbe
{
    /// <summary>Null before the receiver is attached or when a transport does not report receive evidence.</summary>
    ReceivePathSnapshot? ReceivePath { get; }
}

/// <summary>A bounded interruption record. Only successful intake or an independent receive check can clear it.</summary>
public sealed class ReceivePathSnapshot
{
    public ReceivePathSnapshot(int consecutiveErrors = 0, DateTimeOffset? firstFailureAtUtc = null,
        DateTimeOffset? lastRecoveryAtUtc = null)
    {
        if (consecutiveErrors < 0 || (consecutiveErrors > 0) != firstFailureAtUtc.HasValue ||
            firstFailureAtUtc < lastRecoveryAtUtc)
            throw new ArgumentException("Supply a first failure time for an interrupted receive path.");
        ConsecutiveErrors = consecutiveErrors;
        FirstFailureAtUtc = firstFailureAtUtc?.ToUniversalTime();
        LastRecoveryAtUtc = lastRecoveryAtUtc?.ToUniversalTime();
    }

    public int ConsecutiveErrors { get; }
    public DateTimeOffset? FirstFailureAtUtc { get; }
    public DateTimeOffset? LastRecoveryAtUtc { get; }
}
