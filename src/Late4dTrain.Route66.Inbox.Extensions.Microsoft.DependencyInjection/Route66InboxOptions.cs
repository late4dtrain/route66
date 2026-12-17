using System.Data.Common;
using Late4dTrain.Route66.Inbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66InboxOptions : HandlerStoreOptions<IInboxStore>
{
    internal Route66InboxOptions(Route66Builder builder) : base(builder, "Inbox") { }

    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(1);
    public int BatchSize { get; set; } = 1000;

    public HandlerStoreBuilder UseSqlServerStore(Func<DbConnection> factory) => UseStore(_ => new RelationalInboxStore(factory, postgres: false));
    public HandlerStoreBuilder UsePostgreSqlStore(Func<DbConnection> factory) => UseStore(_ => new RelationalInboxStore(factory, postgres: true));
    public HandlerStoreBuilder UseInMemoryStore() => UseStore(provider => new InMemoryInboxStore(provider.GetService<TimeProvider>()));

    internal InboxSettings RegisterStore() => new(
        Register<HandlerInbox>(useBrokerCache: false, deferCommandActivation: true),
        Retention, CleanupInterval, BatchSize);
}
