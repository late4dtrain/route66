namespace Late4dTrain.Route66.Inbox;

internal sealed class InboxSettings
{
    public bool EnsureCreated { get; }
    public TimeSpan CleanupInterval { get; }
    public TimeSpan Retention { get; }
    public int BatchSize { get; }

    public InboxSettings(bool ensureCreated, TimeSpan retention, TimeSpan cleanupInterval, int batchSize)
    {
        if (cleanupInterval < TimeSpan.FromMilliseconds(1) ||
            cleanupInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(CleanupInterval), cleanupInterval,
                "The inbox cleanup interval must be between 1 and 4,294,967,294 milliseconds.");
        }

        if (retention < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(Retention), retention,
                "Keep completed receipts for at least one millisecond.");
        }

        BatchSize = batchSize > 0 ? batchSize : throw new ArgumentOutOfRangeException(nameof(BatchSize));
        EnsureCreated = ensureCreated;
        CleanupInterval = cleanupInterval;
        Retention = retention;
    }
}
