using System.Data.Common;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66OutboxOptions
{
    internal Route66OutboxOptions(IServiceCollection services) => Services = services;
    internal IServiceCollection Services { get; }
    internal ServiceDescriptor? StoreRegistration { get; private set; }
    internal HashSet<Type> Contracts { get; } = new();

    public bool EnsureCreated { get; set; }
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public int BatchSize { get; set; } = 100;

    /// <summary>JSON options for the stored message snapshots. Independent of the transport wire format.</summary>
    public JsonSerializerOptions SerializerOptions { get; set; } = new();

    /// <summary>Limit the outbox to these incoming contracts. Without a filter it covers all ordinary commands and events.</summary>
    public void For<TMessage>() where TMessage : IMessage
    {
        if (!typeof(ICommand).IsAssignableFrom(typeof(TMessage)) && !typeof(IEvent).IsAssignableFrom(typeof(TMessage)))
        {
            throw new ArgumentException($"An outbox requires a command or event. {typeof(TMessage).FullName} is neither.");
        }

        Contracts.Add(typeof(TMessage));
    }

    public void UseSqlServer(Func<DbConnection> factory) => UseStore(new RelationalOutboxStore(factory, postgres: false));
    public void UsePostgreSql(Func<DbConnection> factory) => UseStore(new RelationalOutboxStore(factory, postgres: true));
    public void UseInMemoryStore() => UseStore(provider => new InMemoryOutboxStore(provider.GetService<TimeProvider>()));

    /// <summary>Use a store owned and disposed by the caller.</summary>
    public void UseStore(IOutboxStore store)
    {
        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        EnsureStoreNotSelected();
        StoreRegistration = ServiceDescriptor.Singleton<IOutboxStore>(store);
    }

    /// <summary>Let the service provider create and dispose its singleton store.</summary>
    public void UseStore(Func<IServiceProvider, IOutboxStore> factory)
    {
        EnsureStoreNotSelected();
        StoreRegistration = ServiceDescriptor.Singleton<IOutboxStore>(factory ?? throw new ArgumentNullException(nameof(factory)));
    }

    private void EnsureStoreNotSelected()
    {
        if (StoreRegistration is not null)
        {
            throw new InvalidOperationException("Select exactly one outbox store.");
        }
    }
}
