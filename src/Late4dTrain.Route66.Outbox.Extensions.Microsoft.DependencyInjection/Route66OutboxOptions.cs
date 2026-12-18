using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66OutboxOptions : HandlerStoreOptions<IOutboxStore>
{
    private readonly Dictionary<(string Kind, string Contract), OutboxMigration> _migrations = new();

    internal Route66OutboxOptions(Route66Builder builder) : base(builder, "Outbox") { }

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Failed sends at one position before quarantine, including the first. Null keeps retrying indefinitely.</summary>
    public int? MaxDeliveryAttempts { get; set; }
    /// <summary>Maximum retry window from the first failure at a position when MaxDeliveryAttempts is enabled.</summary>
    public TimeSpan MaxDeliveryAge { get; set; } = TimeSpan.FromDays(1);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>Maximum time per outgoing send, with lease renewal. Defaults to five minutes with MaxDeliveryAttempts.</summary>
    public TimeSpan? DeliveryTimeout { get; set; }
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public int BatchSize { get; set; } = 100;
    public CleanupOptions? Cleanup { get; set; }

    /// <summary>Also allow explicit producer transactions outside handlers.</summary>
    public bool EnableProducers { get; set; }

    /// <summary>Enable producers and the worker without enrolling any incoming handlers.</summary>
    public bool ProducerOnly { get; set; }

    /// <summary>JSON options for the stored message snapshots. Independent of the transport wire format.</summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = new();

    /// <summary>Replay a retired event name through a registered publication, optionally converting the stored JSON.</summary>
    public void MapSavedEvent<T>(string oldWireName, Func<JsonElement, T>? convert = null) where T : IEvent =>
        Map("event", oldWireName, OutboxMigration.Event(convert));

    /// <summary>Replay a retired command name through a registered send, optionally converting the stored JSON.</summary>
    public void MapSavedCommand<T>(string oldWireName, Func<JsonElement, T>? convert = null) where T : ICommand =>
        Map("command", oldWireName, OutboxMigration.Command(convert));

    private void Map(string kind, string oldWireName, OutboxMigration migration)
    {
        if (string.IsNullOrWhiteSpace(oldWireName))
            throw new ArgumentException("Provide the retired wire name.", nameof(oldWireName));
        if (!_migrations.TryAdd((kind, oldWireName), migration))
            throw new InvalidOperationException($"A saved {kind} mapping already exists for '{oldWireName}'.");
    }

    public HandlerStoreBuilder UseInMemoryStore() => UseStore(provider => new InMemoryOutboxStore(provider.GetService<TimeProvider>()));

    internal OutboxSettings RegisterStore() => new(
        ProducerOnly ? RegisterStoreOnly() :
            Register<HandlerOutbox>(useBrokerCache: true, deferCommandActivation: false, probePreviousOwnership: true),
        PollInterval, RetryDelay, LeaseDuration, Retention, BatchSize, SerializerOptions, MaxDeliveryAttempts, MaxDeliveryAge,
        _migrations, DeliveryTimeout);
}
