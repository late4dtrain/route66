using System.Data.Common;
using System.Text.Json;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66OutboxOptions : HandlerStoreOptions<IOutboxStore>
{
    internal Route66OutboxOptions(Route66Builder builder) : base(builder, "Outbox") { }

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public int BatchSize { get; set; } = 100;

    /// <summary>JSON options for the stored message snapshots. Independent of the transport wire format.</summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = new();

    public HandlerStoreBuilder UseSqlServerStore(Func<DbConnection> factory) => UseStore(_ => new RelationalOutboxStore(factory, postgres: false));
    public HandlerStoreBuilder UsePostgreSqlStore(Func<DbConnection> factory) => UseStore(_ => new RelationalOutboxStore(factory, postgres: true));
    public HandlerStoreBuilder UseInMemoryStore() => UseStore(provider => new InMemoryOutboxStore(provider.GetService<TimeProvider>()));

    internal OutboxSettings RegisterStore() => new(
        Register<HandlerOutbox>(useBrokerCache: true, deferCommandActivation: false),
        PollInterval, RetryDelay, LeaseDuration, Retention, BatchSize, SerializerOptions);
}
