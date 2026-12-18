using Late4dTrain.Route66.Recoverability;

namespace Late4dTrain.Route66.Recovery;

/// <summary>One delayed attempt includes a complete local handler retry budget.</summary>
public sealed class RecoveryPolicy
{
    internal byte[]? CursorKey { get; private set; }

    /// <summary>Supply the same random 32-byte secret on replicas that share quarantine pagination.
    /// Omitting this option limits cursors to the current process.</summary>
    public void UseCursorSigningKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new ArgumentException("Supply a random 32-byte key.", nameof(key));
        CursorKey = key.ToArray();
    }

    public int MaxAttempts { get; set; } = 5;
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(1);
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromHours(1);
    public double BackoffMultiplier { get; set; } = 2;
    public double JitterRatio { get; set; } = 0.2;
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public int BatchSize { get; set; } = 20;
    public int MaxBodyBytes { get; set; } = 1024 * 1024;
    public bool EnsureCreated { get; set; }

    internal RecoveryPolicy Snapshot()
    {
        if (MaxAttempts is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(MaxAttempts));
        if (BatchSize is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(BatchSize));
        if (MaxBodyBytes is < 1 or > 8 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(MaxBodyBytes));
        Check(MaxAge, nameof(MaxAge), 1, TimeSpan.FromDays(3650));
        Check(Retention, nameof(Retention), 1, TimeSpan.FromDays(3650));
        Check(PollInterval, nameof(PollInterval), 1, TimeSpan.FromDays(30));
        Check(LeaseDuration, nameof(LeaseDuration), 30, TimeSpan.FromDays(30));
        Check(InitialDelay, nameof(InitialDelay), 1, TimeSpan.FromDays(30));
        _ = Backoff();
        return (RecoveryPolicy)MemberwiseClone();
    }

    private static void Check(TimeSpan value, string name, int minMs, TimeSpan max)
    {
        if (value < TimeSpan.FromMilliseconds(minMs) || value > max) throw new ArgumentOutOfRangeException(name);
    }

    internal RecoverabilityPolicy Backoff() => new(new RecoverabilityOptions
    {
        InitialDelay = InitialDelay,
        MaxDelay = MaxDelay,
        BackoffMultiplier = BackoffMultiplier,
        JitterRatio = JitterRatio
    });
}
