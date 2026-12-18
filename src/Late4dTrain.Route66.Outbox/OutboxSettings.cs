using System.Text.Json;

namespace Late4dTrain.Route66.Outbox;

internal sealed class OutboxSettings
{
    public bool EnsureCreated { get; }
    public TimeSpan PollInterval { get; }
    public TimeSpan RetryDelay { get; }
    public int? MaxDeliveryAttempts { get; }
    public TimeSpan MaxDeliveryAge { get; }
    public TimeSpan LeaseDuration { get; }
    public TimeSpan? DeliveryTimeout { get; }
    public TimeSpan Retention { get; }
    public int BatchSize { get; }
    public JsonSerializerOptions Json { get; }
    public IReadOnlyDictionary<(string Kind, string Contract), OutboxMigration> Migrations { get; }

    public OutboxSettings(bool ensureCreated, TimeSpan pollInterval, TimeSpan retryDelay, TimeSpan leaseDuration,
        TimeSpan retention, int batchSize, JsonSerializerOptions serializerOptions, int? maxDeliveryAttempts, TimeSpan maxDeliveryAge,
        IDictionary<(string Kind, string Contract), OutboxMigration> migrations, TimeSpan? deliveryTimeout = null)
    {
        EnsureCreated = ensureCreated;
        PollInterval = Positive(pollInterval, nameof(PollInterval));
        if (PollInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(PollInterval));
        }

        RetryDelay = Positive(retryDelay, nameof(RetryDelay));
        MaxDeliveryAttempts = maxDeliveryAttempts is <= 0
            ? throw new ArgumentOutOfRangeException(nameof(MaxDeliveryAttempts)) : maxDeliveryAttempts;
        MaxDeliveryAge = Positive(maxDeliveryAge, nameof(MaxDeliveryAge));
        LeaseDuration = Positive(leaseDuration, nameof(LeaseDuration));
        DeliveryTimeout = deliveryTimeout ?? (maxDeliveryAttempts.HasValue ? TimeSpan.FromMinutes(5) : null);
        if (DeliveryTimeout < TimeSpan.FromMilliseconds(1) || DeliveryTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(DeliveryTimeout));
        Retention = Positive(retention, nameof(Retention));
        BatchSize = batchSize > 0 ? batchSize : throw new ArgumentOutOfRangeException(nameof(BatchSize));
        Json = new JsonSerializerOptions(serializerOptions);
        Migrations = new Dictionary<(string Kind, string Contract), OutboxMigration>(migrations);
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
