using System.Text.Json;

namespace Late4dTrain.Route66.Outbox;

internal sealed class OutboxSettings
{
    public bool EnsureCreated { get; }
    public TimeSpan PollInterval { get; }
    public TimeSpan RetryDelay { get; }
    public TimeSpan LeaseDuration { get; }
    public TimeSpan Retention { get; }
    public int BatchSize { get; }
    public JsonSerializerOptions Json { get; }

    public OutboxSettings(bool ensureCreated, TimeSpan pollInterval, TimeSpan retryDelay, TimeSpan leaseDuration, TimeSpan retention, int batchSize, JsonSerializerOptions serializerOptions)
    {
        EnsureCreated = ensureCreated;
        PollInterval = Positive(pollInterval, nameof(PollInterval));
        if (PollInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        }

        RetryDelay = Positive(retryDelay, nameof(RetryDelay));
        LeaseDuration = Positive(leaseDuration, nameof(LeaseDuration));
        Retention = Positive(retention, nameof(Retention));
        BatchSize = batchSize > 0 ? batchSize : throw new ArgumentOutOfRangeException(nameof(BatchSize));
        Json = new JsonSerializerOptions(serializerOptions);
    }

    private static TimeSpan Positive(TimeSpan value, string name)
    {
        if (value < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(name, value, "An outbox duration must be at least one millisecond.");
        }

        return value;
    }
}
