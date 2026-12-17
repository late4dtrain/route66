namespace Late4dTrain.Route66.Capacity;

/// <summary>Per-process, per-destination publisher limits. A batch occupies one slot and consumes one token per item.</summary>
public sealed class BrokerCapacityOptions
{
    public int MaxInFlight { get; set; } = 16;
    public int QueueLimit { get; set; } = 64;
    public TimeSpan AdmissionTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public int RatePerSecond { get; set; }
    public int Burst { get; set; }
    public int FailureThreshold { get; set; } = 5;
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(10);
    public double JitterFraction { get; set; } = 0.2;

    public BrokerCapacityOptions Snapshot()
    {
        var copy = (BrokerCapacityOptions)MemberwiseClone();
        if (copy.MaxInFlight is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(MaxInFlight));
        if (copy.QueueLimit is < 0 or > 65536) throw new ArgumentOutOfRangeException(nameof(QueueLimit));
        if (copy.RatePerSecond is < 0 or > 1000000) throw new ArgumentOutOfRangeException(nameof(RatePerSecond));
        if (copy.Burst is < 0 or > 1000000 || (copy.Burst == 0) != (copy.RatePerSecond == 0))
            throw new ArgumentOutOfRangeException(nameof(Burst), "Configure rate and burst together.");
        if (copy.FailureThreshold is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(FailureThreshold));
        if (!(copy.JitterFraction >= 0 && copy.JitterFraction <= 1)) throw new ArgumentOutOfRangeException(nameof(JitterFraction));
        Validate(copy.AdmissionTimeout, nameof(AdmissionTimeout));
        Validate(copy.FailureWindow, nameof(FailureWindow));
        Validate(copy.BreakDuration, nameof(BreakDuration));
        return copy;

        static void Validate(TimeSpan duration, string name)
        {
            if (duration < TimeSpan.FromMilliseconds(1) || duration > TimeSpan.FromHours(1))
                throw new ArgumentOutOfRangeException(name);
        }
    }
}

public sealed class BrokerOverloadedException : InvalidOperationException
{
    public BrokerOverloadedException(string reason) : this(reason, null) { }

    internal BrokerOverloadedException(string reason, TimeSpan? retryAfter)
        : base("Broker capacity unavailable (" + reason + ").")
    {
        Reason = reason;
        RetryAfter = retryAfter;
    }

    public string Reason { get; }
    /// <summary>Remaining circuit cooldown at the time of rejection, when known.</summary>
    public TimeSpan? RetryAfter { get; }
}
