using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Inbox.Tests;

public class InboxRegistrationTests
{
    [Fact]
    public void RequiresOneExplicitStoreAndOneRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseInbox(_ => { })));
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseInbox(o =>
        {
            o.UseInMemoryStore();
            o.UseInMemoryStore();
        })));
        services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore()));
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInstanceAndAFactoryCannotBothSupplyTheStore(bool instanceFirst)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes => routes.UseInbox(options =>
        {
            if (instanceFirst)
            {
                options.UseStore(new TestStore());
                options.UseStore(_ => new TestStore());
            }
            else
            {
                options.UseStore(_ => new TestStore());
                options.UseStore(new TestStore());
            }
        })));
    }

    [Fact]
    public async Task ACallerProvidedStoreOutlivesTheProvidersSharingIt()
    {
        using var store = new DisposableStore();
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseInbox(options => options.UseStore(store)));

        using (var first = services.BuildServiceProvider())
        {
            Assert.Same(store, first.GetRequiredService<IInboxStore>());
        }
        Assert.Equal(0, store.Disposals);

        await using (var second = services.BuildServiceProvider())
        {
            Assert.Same(store, second.GetRequiredService<InboxMaintenance>().Store);
        }
        Assert.Equal(0, store.Disposals);
    }

    [Fact]
    public async Task TheProviderDisposesItsFactoryCreatedSingletonOnce()
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseInbox(options => options.UseStore(_ => new DisposableStore())));

        DisposableStore store;
        await using (var provider = services.BuildServiceProvider())
        {
            store = Assert.IsType<DisposableStore>(provider.GetRequiredService<IInboxStore>());
            Assert.Same(store, provider.GetRequiredService<InboxMaintenance>().Store);
            Assert.Equal(0, store.Disposals);
        }
        Assert.Equal(1, store.Disposals);
    }

    [Fact]
    public void RejectsAQueryContract()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddRoute66(r => r.UseInbox(o => o.For<Price>())));
    }

    [Theory]
    [InlineData("Retention", "00:00:00")]
    [InlineData("CleanupInterval", "-00:00:01")]
    [InlineData("CleanupInterval", "00:00:00.0001")]
    [InlineData("CleanupInterval", "50.00:00:00")]
    [InlineData("BatchSize", "0")]
    public void InvalidSettingsAreRejectedAtRegistration(string key, string value)
    {
        var config = Config(key, value);
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddRoute66(config,
            routes => routes.UseInbox(o => o.UseInMemoryStore())));
        Assert.Equal(key, error.ParamName);
    }

    [Fact]
    public void UnknownSettingsAreNamed()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(Config("Retenton", "00:01:00"),
            routes => routes.UseInbox(o => o.UseInMemoryStore())));
        Assert.Contains("Inbox:Retenton", error.Message);
    }

    [Fact]
    public async Task ConfigurationIsOptInAndCodeOverridesSettingsWithoutOpeningTheDatabase()
    {
        var config = Config("BatchSize", "9");
        var services = new ServiceCollection();
        services.AddRoute66(config);
        await using (var original = services.BuildServiceProvider())
        {
            Assert.Null(original.GetService<IInboxStore>());
        }

        services.AddRoute66(config, routes => routes.UseInbox(o =>
        {
            Assert.Equal(9, o.BatchSize);
            o.BatchSize = 3;
            o.UseSqlServer(() => throw new InvalidOperationException("Unexpected connection"));
        }));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        Assert.Equal(3, provider.GetRequiredService<InboxSettings>().BatchSize);
        Assert.Null(provider.GetService<OutboxDispatcher>());
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IInboxSession>();
        Assert.Throws<InvalidOperationException>(() => session.Connection);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RejectsOverlappingInboxAndOutboxAcrossRegistrations(bool inboxFirst, bool all)
    {
        var services = new ServiceCollection();
        void Inbox() => services.AddRoute66(routes => routes.UseInbox(o =>
        {
            if (!all)
            {
                o.For<Accept>();
            }
            o.UseInMemoryStore();
        }));
        void Outbox() => services.AddRoute66(routes => routes.UseOutbox(o =>
        {
            o.For<Accept>();
            o.UseInMemoryStore();
        }));

        if (inboxFirst)
        {
            Inbox();
        }
        else
        {
            Outbox();
        }

        var error = Assert.Throws<InvalidOperationException>(inboxFirst ? Outbox : Inbox);
        Assert.Contains("UseInbox", error.Message);
        Assert.Contains("UseOutbox", error.Message);
    }

    [Fact]
    public async Task SeparateContractsUseTheirOwnReceiptAndSendingBehavior()
    {
        var services = new ServiceCollection();
        var handlers = new Recorders();
        services.AddSingleton<ICommandHandler<Accept>>(handlers);
        services.AddSingleton<ICommandHandler<Dispatch>>(handlers);
        services.AddSingleton<IEventHandler<Notice>>(handlers);
        services.AddRoute66(routes => routes.UseInbox(options =>
        {
            options.For<Accept>();
            options.UseInMemoryStore();
        }));
        services.AddRoute66(routes =>
        {
            routes.UseOutbox(options =>
            {
                options.For<Dispatch>();
                options.UseInMemoryStore();
            });
            routes.UseDirect(direct =>
            {
                direct.Send<Accept>();
                direct.Send<Dispatch>();
                direct.Publish<Notice>();
            });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<ICommandRouter>();
        for (var i = 0; i < 2; i++)
        {
            using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("id", "conversation", null));
            await router.SendAsync(new Accept());
            await router.SendAsync(new Dispatch());
        }

        Assert.Equal(new[] { "inbox", "notice", "accepted", "outbox", "dispatched", "notice" }, handlers.Steps);
    }

    [Fact]
    public async Task AnUnavailableInboxCannotRunTheHandlerAndACommittedDuplicateDoesNotConstructIt()
    {
        var store = new TestStore { Unavailable = true };
        var services = new ServiceCollection();
        var activations = 0;
        services.AddTransient<ICommandHandler<Accept>>(_ =>
        {
            activations++;
            return new Recorders();
        });
        services.AddRoute66(routes =>
        {
            routes.UseInbox(options =>
            {
                options.UseStore(store);
                options.EnsureCreated = true;
            });
            routes.UseDirect(direct =>
            {
                direct.Send<Accept>();
                direct.Publish<Notice>();
            });
        });
        await using var provider = services.BuildServiceProvider();
        var router = provider.GetRequiredService<ICommandRouter>();
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("same", "id", null));
        await Assert.ThrowsAsync<IOException>(() => router.SendAsync(new Accept()));
        Assert.Equal(0, activations);
        store.Unavailable = false;
        await router.SendAsync(new Accept());
        await router.SendAsync(new Accept());
        Assert.Equal(1, activations);
        Assert.Equal(2, store.Initializations);
    }

    [Fact]
    public async Task AProviderKeepsItsInboxSelectionWhenRegistrationsChange()
    {
        var services = new ServiceCollection();
        var handlers = new Recorders();
        services.AddSingleton<IEventHandler<Notice>>(handlers);
        services.AddRoute66(r => r.UseDirect(d => d.Publish<Notice>()));
        await using var before = services.BuildServiceProvider();
        services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore()));
        await using var after = services.BuildServiceProvider();
        services.Clear();

        using var sending = MessageScope.BeginSendingAs(new MessageMetadata("one", "id", null));
        for (var i = 0; i < 2; i++)
        {
            await before.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
            await after.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
        }

        Assert.Equal(3, handlers.Steps.Count);
    }

    [Fact]
    public async Task RemovingTheLastSubscriberBeforeBuildingTheProviderLeavesNoReceipt()
    {
        var services = new ServiceCollection();
        var subscriber = new Recorders();
        var store = new InMemoryInboxStore();
        services.AddSingleton<IEventHandler<Notice>>(subscriber);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Publish<Notice>());
            routes.UseInbox(options => options.UseStore(store));
        });
        services.RemoveAll<IEventHandler<Notice>>();

        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("notice-1", "conversation", null));
        await using (var empty = services.BuildServiceProvider())
        {
            await empty.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
        }
        Assert.Empty(subscriber.Steps);

        services.AddSingleton<IEventHandler<Notice>>(subscriber);
        await using var restored = services.BuildServiceProvider();
        var router = restored.GetRequiredService<IEventRouter>();
        await router.PublishAsync(new Notice());
        await router.PublishAsync(new Notice());
        Assert.Equal("notice", Assert.Single(subscriber.Steps));
    }

    [Fact]
    public async Task ExplicitlyRegisteredSubscriberCollectionsUseTheInbox()
    {
        var services = new ServiceCollection();
        var subscriber = new Recorders();
        services.AddSingleton<IEnumerable<IEventHandler<Notice>>>(new IEventHandler<Notice>[] { subscriber });
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Publish<Notice>());
            routes.UseInbox(options => options.UseInMemoryStore());
        });
        await using var provider = services.BuildServiceProvider();
        var router = provider.GetRequiredService<IEventRouter>();
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("notice-2", "conversation", null));

        await router.PublishAsync(new Notice());
        await router.PublishAsync(new Notice());

        Assert.Equal("notice", Assert.Single(subscriber.Steps));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManuallyConstructedRunnersEnrollOpenGenericAndLateSubscribers(bool openGeneric)
    {
        var services = new ServiceCollection();
        var handlers = new Recorders();
        services.AddSingleton(handlers);
        if (openGeneric)
        {
            services.AddTransient(typeof(IEventHandler<>), typeof(Subscriber<>));
        }
        services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore()));
        if (!openGeneric)
        {
            services.AddSingleton<IEventHandler<Notice>>(handlers);
        }
        await using var provider = services.BuildServiceProvider();
        var runner = new HandlerRunner(provider.GetRequiredService<IServiceScopeFactory>());
        var metadata = new MessageMetadata("one", "id", null);
        await runner.RunEventHandlersAsync(new Notice(), metadata);
        await runner.RunEventHandlersAsync(new Notice(), metadata);
        Assert.Single(handlers.Steps);
    }

    [Fact]
    public async Task AnOrdinarySubscriberAddedAfterASagaStillCommitsOneReceipt()
    {
        var services = new ServiceCollection();
        var handlers = new Recorders();
        services.AddRoute66(routes =>
        {
            routes.UseInbox(o => o.UseInMemoryStore());
            routes.UseDirect(d => d.Publish<Notice>());
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<NoticeWorkflow, State>().Named("notices").StartsWith<Notice>(_ => "notice");
            });
        });
        services.AddSingleton<IEventHandler<Notice>>(handlers);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<IEventRouter>();
        using var incoming = MessageScope.BeginSendingAs(new MessageMetadata("one", "id", null));
        await router.PublishAsync(new Notice());
        await router.PublishAsync(new Notice());

        Assert.Single(handlers.Steps);
        Assert.NotNull(await provider.GetRequiredService<ISagaStateStore>().FindAsync("notices", "notice"));
    }

    [Fact]
    public async Task AGlobalInboxLeavesSagaOnlyCommandsAndUnsubscribedEventsAlone()
    {
        var store = new TestStore { Unavailable = true };
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.UseInbox(o =>
            {
                o.UseStore(store);
                o.EnsureCreated = true;
            });
            routes.UseDirect(direct =>
            {
                direct.Send<Accept>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("orders").StartsWith<Accept>(_ => "order");
                sagas.Add<NoticeWorkflow, State>().Named("notices").StartsWith<Notice>(_ => "notice");
            });
        });
        await using var provider = services.BuildServiceProvider();
        var router = provider.GetRequiredService<IRoute66Router>();
        await router.SendAsync(new Accept());
        await router.PublishAsync(new Notice());
        await provider.GetRequiredService<HandlerRunner>().RunEventHandlersAsync(new Unsubscribed(), MessageMetadata.ForNewMessage());
        Assert.NotNull(await provider.GetRequiredService<ISagaStateStore>().FindAsync("orders", "order"));
        Assert.NotNull(await provider.GetRequiredService<ISagaStateStore>().FindAsync("notices", "notice"));
        Assert.Equal(0, store.Initializations);
    }

    [Fact]
    public async Task WorkerPurgesOnlyTheConfiguredOwnerAndPageAndStopsDuringDelay()
    {
        var store = new TestStore();
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseInbox(o =>
        {
            o.UseStore(store);
            o.Retention = TimeSpan.FromHours(4);
            o.CleanupInterval = TimeSpan.FromHours(1);
            o.BatchSize = 12;
        }));
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>());
        await worker.StartAsync(default);
        try
        {
            var batch = await store.Purged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((provider.GetRequiredService<InboxMaintenance>().Owner, TimeSpan.FromHours(4), 12), batch);
        }
        finally
        {
            await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static IConfiguration Config(string name, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Inbox:" + name] = value }).Build();

    public sealed record Accept : ICommand;
    public sealed record Dispatch : ICommand;
    public sealed record Notice : IEvent;
    public sealed record Unsubscribed : IEvent;
    public sealed record Price : IQuery<int>;
    public sealed class State { }

    public sealed class Workflow : IStartSagaHandler<State, Accept>
    {
        public Task HandleAsync(ISagaContext<State, Accept> context, CancellationToken token) => Task.CompletedTask;
    }

    public sealed class NoticeWorkflow : IStartSagaHandler<State, Notice>
    {
        public Task HandleAsync(ISagaContext<State, Notice> context, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class Subscriber<T> : IEventHandler<T> where T : IEvent
    {
        private readonly Recorders _recorders;

        public Subscriber(Recorders recorders) => _recorders = recorders;

        public Task HandleAsync(IMessageContext<T> context, CancellationToken token)
        {
            _recorders.Steps.Add("notice");
            return Task.CompletedTask;
        }
    }

    private sealed class Recorders : ICommandHandler<Accept>, ICommandHandler<Dispatch>, IEventHandler<Notice>
    {
        public List<string> Steps { get; } = new();

        public async Task HandleAsync(IMessageContext<Accept> context, CancellationToken token)
        {
            Steps.Add("inbox");
            await context.PublishAsync(new Notice(), token);
            Steps.Add("accepted");
        }

        public async Task HandleAsync(IMessageContext<Dispatch> context, CancellationToken token)
        {
            Steps.Add("outbox");
            await context.PublishAsync(new Notice(), token);
            Steps.Add("dispatched");
        }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Steps.Add("notice");
            return Task.CompletedTask;
        }
    }

    private sealed class DisposableStore : TestStore, IDisposable, IAsyncDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose() => Disposals++;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }

    private class TestStore : IInboxStore
    {
        private readonly InMemoryInboxStore _inner = new();
        public int Initializations { get; private set; }
        public bool Unavailable { get; set; }
        public TaskCompletionSource<(string, TimeSpan, int)> Purged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken token)
        {
            Initializations++;
            return Unavailable ? throw new IOException("Storage unavailable.") : Task.CompletedTask;
        }

        public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
            => _inner.BeginAsync(owner, id, token);

        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
        {
            Purged.TrySetResult((owner, retention, maxCount));
            return _inner.PurgeAsync(owner, retention, maxCount, token);
        }
    }
}
