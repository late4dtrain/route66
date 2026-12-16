using System.Text.Json;
using Late4dTrain.Route66.DependencyInjection;

namespace Late4dTrain.Route66.Outbox;

internal sealed class OutboxSettings
{
    private readonly HashSet<Type> _contracts;
    public bool AppliesTo(Type contract) => _contracts.Count == 0 || _contracts.Contains(contract);
    public bool EnsureCreated { get; }
    public TimeSpan PollInterval { get; }
    public TimeSpan RetryDelay { get; }
    public TimeSpan LeaseDuration { get; }
    public TimeSpan Retention { get; }
    public int BatchSize { get; }
    public JsonSerializerOptions Json { get; }

    public OutboxSettings(Route66OutboxOptions options)
    {
        _contracts = new HashSet<Type>(options.Contracts);
        EnsureCreated = options.EnsureCreated;
        PollInterval = Positive(options.PollInterval, nameof(options.PollInterval));
        if (PollInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(options.PollInterval));
        }

        RetryDelay = Positive(options.RetryDelay, nameof(options.RetryDelay));
        LeaseDuration = Positive(options.LeaseDuration, nameof(options.LeaseDuration));
        Retention = Positive(options.Retention, nameof(options.Retention));
        BatchSize = options.BatchSize > 0 ? options.BatchSize : throw new ArgumentOutOfRangeException(nameof(options.BatchSize));
        Json = new JsonSerializerOptions(options.SerializerOptions);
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
