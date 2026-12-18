namespace Late4dTrain.Route66.Querying;

/// <summary>Limits shared by query routes on one answer receiver or reply channel.</summary>
public sealed class BrokerQueryOptions
{
    /// <summary>Optional budget from admission through reply deserialization. QueryTimeout still bounds the reply wait.</summary>
    public TimeSpan? TotalTimeout { get; set; }

    /// <summary>Maximum simultaneous queries, independent of publisher permits. Null leaves the count uncapped.</summary>
    public int? MaxPending { get; set; }

    /// <summary>Maximum time to retire the shared reply resource on shutdown.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public BrokerQueryOptions Snapshot()
    {
        var copy = (BrokerQueryOptions)MemberwiseClone();
        if (copy.MaxPending is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(MaxPending));
        if (copy.TotalTimeout is { } total) Validate(total, nameof(TotalTimeout));
        Validate(copy.ShutdownTimeout, nameof(ShutdownTimeout));
        return copy;

        static void Validate(TimeSpan value, string name)
        {
            if (value < TimeSpan.FromMilliseconds(1) || value > TimeSpan.FromHours(24))
                throw new ArgumentOutOfRangeException(name);
        }
    }
}
