using System.Data.Common;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Inbox;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66InboxOptions
{
    internal Route66InboxOptions(IServiceCollection services) => Services = services;
    internal IServiceCollection Services { get; }
    internal Func<IServiceProvider, IInboxStore>? StoreFactory { get; private set; }
    internal HashSet<Type> Contracts { get; } = new();

    /// <summary>Create the inbox schema on first use. Application tables are provisioned separately.</summary>
    public bool EnsureCreated { get; set; }
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(1);
    public int BatchSize { get; set; } = 1000;

    /// <summary>Enroll this incoming contract. Omit filters to enroll all ordinary commands and events.</summary>
    public void For<TMessage>() where TMessage : IMessage
    {
        if (!typeof(ICommand).IsAssignableFrom(typeof(TMessage)) && !typeof(IEvent).IsAssignableFrom(typeof(TMessage)))
        {
            throw new ArgumentException($"An inbox requires a command or event. {typeof(TMessage).FullName} is neither.");
        }

        Contracts.Add(typeof(TMessage));
    }

    public void UseSqlServer(Func<DbConnection> factory) => UseStore(new RelationalInboxStore(factory, postgres: false));
    public void UsePostgreSql(Func<DbConnection> factory) => UseStore(new RelationalInboxStore(factory, postgres: true));
    public void UseInMemoryStore() => UseStore(provider => new InMemoryInboxStore(provider.GetService<TimeProvider>()));

    public void UseStore(IInboxStore store)
    {
        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        UseStore(_ => store);
    }

    public void UseStore(Func<IServiceProvider, IInboxStore> factory)
    {
        if (StoreFactory is not null)
        {
            throw new InvalidOperationException("Select exactly one inbox store.");
        }

        StoreFactory = factory ?? throw new ArgumentNullException(nameof(factory));
    }
}
