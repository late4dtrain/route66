using System.Text.Json;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66OutboxOptions : HandlerStoreOptions<IOutboxStore>
{
    internal Route66OutboxOptions(Route66Builder builder) : base(builder, "Outbox") { }

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Failed sends at one position before quarantine, including the first. Null keeps retrying indefinitely.</summary>
    public int? MaxDeliveryAttempts { get; set; }
    /// <summary>Maximum retry window from the first failure at a position when MaxDeliveryAttempts is enabled.</summary>
    public TimeSpan MaxDeliveryAge { get; set; } = TimeSpan.FromDays(1);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public int BatchSize { get; set; } = 100;

    /// <summary>Also allow explicit producer transactions outside handlers.</summary>
    public bool EnableProducers { get; set; }

    /// <summary>Enable producers and the worker without enrolling any incoming handlers.</summary>
    public bool ProducerOnly { get; set; }

    /// <summary>JSON options for the stored message snapshots. Independent of the transport wire format.</summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = new();

    public HandlerStoreBuilder UseInMemoryStore() => UseStore(provider => new InMemoryOutboxStore(provider.GetService<TimeProvider>()));

    internal OutboxSettings RegisterStore() => new(
        ProducerOnly ? RegisterStoreOnly() :
            Register<HandlerOutbox>(useBrokerCache: true, deferCommandActivation: false, probePreviousOwnership: true),
        PollInterval, RetryDelay, LeaseDuration, Retention, BatchSize, SerializerOptions, MaxDeliveryAttempts, MaxDeliveryAge);
}
