using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class InboxRegistrationTests
{
    [Theory]
    [AutoData]
    public void RequiresOneExplicitStoreAndOneRegistration(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnUnconfiguredInbox())
            .When(_ => fixture.WhenRegisteringWithoutAStoreOrWithTwoStores())
            .Then(_ => fixture.ThenExactlyOneRegistrationWithOneStoreIsAccepted())
            .BDDfy();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInstanceAndAFactoryCannotBothSupplyTheStore(bool instanceFirst)
    {
        var services = new ServiceCollection();
        var error = Record.Exception(() => services.AddRoute66(routes => routes.UseInbox(options =>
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
        error.ShouldBeOfType<InvalidOperationException>();
    }

    [Theory]
    [AutoData]
    public void ACallerProvidedStoreOutlivesTheProvidersSharingIt(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenACallerProvidedStore())
            .When(_ => fixture.WhenTwoProvidersUseAndReleaseTheStore())
            .Then(_ => fixture.ThenOnlyTheCallerCanDisposeTheStore())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TheProviderDisposesItsFactoryCreatedSingletonOnce(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAFactoryCreatedStore())
            .When(_ => fixture.WhenTheProviderReleasesTheSharedStore())
            .Then(_ => fixture.ThenTheStoreWasDisposedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RejectsAQueryContract(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnUnconfiguredInbox())
            .When(_ => fixture.WhenRegisteringAQueryContract())
            .Then(_ => fixture.ThenTheQueryIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("Retention", "00:00:00")]
    [InlineAutoData("CleanupInterval", "-00:00:01")]
    [InlineAutoData("CleanupInterval", "00:00:00.0001")]
    [InlineAutoData("CleanupInterval", "50.00:00:00")]
    [InlineAutoData("BatchSize", "0")]
    public void InvalidSettingsAreRejectedAtRegistration(string key, string value, RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInboxSetting(key, value))
            .When(_ => fixture.WhenEnablingTheConfiguredInbox())
            .Then(_ => fixture.ThenTheInvalidSettingIsNamed(key))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UnknownSettingsAreNamed(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInboxSetting("Retenton", "00:01:00"))
            .When(_ => fixture.WhenEnablingTheConfiguredInbox())
            .Then(_ => fixture.ThenTheUnknownSettingIsNamed("Retenton"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ConfigurationIsOptInAndCodeOverridesSettingsWithoutOpeningTheDatabase(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInboxSetting("BatchSize", "9"))
            .When(_ => fixture.WhenEnablingSqlServerWithAnExplicitBatchSize(3))
            .Then(_ => fixture.ThenCodeOverridesTheConfiguredBatchSize(9, 3))
            .BDDfy();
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

        var error = Record.Exception(inboxFirst ? Outbox : Inbox);
        var message = error.ShouldBeOfType<InvalidOperationException>().Message;
        message.ShouldContain("UseInbox", Case.Sensitive);
        message.ShouldContain("UseOutbox", Case.Sensitive);
    }

    [Theory]
    [AutoData]
    public void SeparateContractsUseTheirOwnReceiptAndSendingBehavior(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenSeparateInboxAndOutboxContracts())
            .When(_ => fixture.WhenEachCommandIsDeliveredTwice(messageId))
            .Then(_ => fixture.ThenOnlyTheInboxNotificationIsPublishedInline())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnUnavailableInboxCannotRunTheHandlerAndACommittedDuplicateDoesNotConstructIt(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenATransientCommandHandler())
            .And(_ => fixture.GivenAnUnavailableInbox())
            .When(_ => fixture.WhenTheCommandIsRetriedAndDuplicatedAfterRecovery(messageId))
            .Then(_ => fixture.ThenOnlyTheSuccessfulDeliveryConstructsTheHandler())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AProviderKeepsItsInboxSelectionWhenRegistrationsChange(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenAnEventSubscriberWithoutAnInbox())
            .When(_ => fixture.WhenPublishingThroughProvidersBuiltBeforeAndAfterRegistration(messageId))
            .Then(_ => fixture.ThenOnlyTheSecondProviderSuppressesTheDuplicate())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RemovingTheLastSubscriberBeforeBuildingTheProviderLeavesNoReceipt(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenTheLastSubscriberWasRemoved())
            .When(_ => fixture.WhenTheNoticeIsPublishedBeforeAndAfterRestoringTheSubscriber(messageId))
            .Then(_ => fixture.ThenTheSubscriberReceivesOneNotice())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ExplicitlyRegisteredSubscriberCollectionsUseTheInbox(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenAnExplicitSubscriberCollection())
            .When(_ => fixture.WhenTheNoticeIsPublishedTwice(messageId))
            .Then(_ => fixture.ThenTheSubscriberReceivesOneNotice())
            .BDDfy();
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
        handlers.Steps.ShouldHaveSingleItem();
    }

    [Theory]
    [AutoData]
    public void AnOrdinarySubscriberAddedAfterASagaStillCommitsOneReceipt(RegistrationFixture fixture, string messageId)
    {
        this.Given(_ => fixture.GivenAnOrdinarySubscriberAddedAfterASaga())
            .When(_ => fixture.WhenTheNoticeIsPublishedTwice(messageId))
            .Then(_ => fixture.ThenTheSubscriberReceivesOneNotice())
            .And(_ => fixture.ThenTheNoticeSagaStarts())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AGlobalInboxLeavesSagaOnlyCommandsAndUnsubscribedEventsAlone(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnUnavailableInboxWithOnlySagaHandlers())
            .When(_ => fixture.WhenDeliveringSagaMessagesAndAnUnsubscribedEvent())
            .Then(_ => fixture.ThenBothSagasStartWithoutInitializingTheInbox())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void WorkerPurgesOnlyTheConfiguredOwnerAndPageAndStopsDuringDelay(RegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInboxWithScheduledCleanup())
            .When(_ => fixture.WhenStoppingTheWorkerDuringTheDelay())
            .Then(_ => fixture.ThenTheWorkerPurgedOnePageForTheConfiguredOwner())
            .BDDfy();
    }

    public sealed class RegistrationFixture
    {
        private readonly ServiceCollection _services = new();
        private readonly TestStore _store = new();
        private readonly Recorders _handlers = new();
        private int _activations;
        private readonly DisposableStore _provided = new();
        private int _disposals;
        private Exception? _error;
        private IConfiguration _configuration = null!;
        private int _configuredBatchSize;
        private int _effectiveBatchSize;
        private (string Owner, TimeSpan Retention, int BatchSize) _batch;
        private string _owner = null!;

        public void GivenAnUnconfiguredInbox()
        {
            _services.Any(service => service.ServiceType == typeof(IInboxStore)).ShouldBeFalse();
        }

        public void WhenRegisteringWithoutAStoreOrWithTwoStores()
        {
            Record.Exception(() => _services.AddRoute66(r => r.UseInbox(_ => { })))
                .ShouldBeOfType<InvalidOperationException>();
            Record.Exception(() => _services.AddRoute66(r => r.UseInbox(o =>
            {
                o.UseInMemoryStore();
                o.UseInMemoryStore();
            }))).ShouldBeOfType<InvalidOperationException>();
        }

        public void ThenExactlyOneRegistrationWithOneStoreIsAccepted()
        {
            _services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore()));
            Record.Exception(() => _services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore())))
                .ShouldBeOfType<InvalidOperationException>();
        }

        public void GivenACallerProvidedStore() =>
            _services.AddRoute66(routes => routes.UseInbox(options => options.UseStore(_provided)));

        public async Task WhenTwoProvidersUseAndReleaseTheStore()
        {
            using (var first = _services.BuildServiceProvider())
            {
                first.GetRequiredService<IInboxStore>().ShouldBeSameAs(_provided);
            }
            _provided.Disposals.ShouldBe(0);

            await using var second = _services.BuildServiceProvider();
            second.GetRequiredService<InboxMaintenance>().Store.ShouldBeSameAs(_provided);
        }

        public void ThenOnlyTheCallerCanDisposeTheStore()
        {
            _provided.Disposals.ShouldBe(0);
            _provided.Dispose();
            _provided.Disposals.ShouldBe(1);
        }

        public void GivenAFactoryCreatedStore() =>
            _services.AddRoute66(routes => routes.UseInbox(options => options.UseStore(_ => new DisposableStore())));

        public async Task WhenTheProviderReleasesTheSharedStore()
        {
            DisposableStore store;
            await using (var provider = _services.BuildServiceProvider())
            {
                store = provider.GetRequiredService<IInboxStore>().ShouldBeOfType<DisposableStore>();
                provider.GetRequiredService<InboxMaintenance>().Store.ShouldBeSameAs(store);
                store.Disposals.ShouldBe(0);
            }
            _disposals = store.Disposals;
        }

        public void ThenTheStoreWasDisposedOnce() => _disposals.ShouldBe(1);

        public void WhenRegisteringAQueryContract() =>
            _error = Record.Exception(() => _services.AddRoute66(r => r.UseInbox(o => o.For<Price>())));

        public void ThenTheQueryIsRejected() => _error.ShouldBeOfType<ArgumentException>();

        public void GivenAnInboxSetting(string key, string value) => _configuration = Config(key, value);

        public void WhenEnablingTheConfiguredInbox() =>
            _error = Record.Exception(() => _services.AddRoute66(_configuration, routes => routes.UseInbox(o => o.UseInMemoryStore())));

        public void ThenTheUnknownSettingIsNamed(string key) =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("Inbox:" + key, Case.Sensitive);

        public void ThenTheInvalidSettingIsNamed(string key) =>
            _error.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe(key);

        public async Task WhenEnablingSqlServerWithAnExplicitBatchSize(int batchSize)
        {
            _services.AddRoute66(_configuration);
            await using (var original = _services.BuildServiceProvider())
            {
                original.GetService<IInboxStore>().ShouldBeNull();
            }

            _services.AddRoute66(_configuration, routes => routes.UseInbox(o =>
            {
                _configuredBatchSize = o.BatchSize;
                o.BatchSize = batchSize;
                o.UseSqlServerStore(() => throw new InvalidOperationException("Unexpected connection"));
            }));
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            _effectiveBatchSize = provider.GetRequiredService<InboxSettings>().BatchSize;
            provider.GetService<OutboxDispatcher>().ShouldBeNull();
            await using var scope = provider.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<IInboxSession>();
            Record.Exception(() => session.Connection).ShouldBeOfType<InvalidOperationException>()
                .Message.ShouldStartWith("No active IInboxSession.", Case.Sensitive);
            Record.Exception(() => session.Transaction).ShouldBeOfType<InvalidOperationException>()
                .Message.ShouldStartWith("No active IInboxSession.", Case.Sensitive);
        }

        public void ThenCodeOverridesTheConfiguredBatchSize(int configured, int effective)
        {
            _configuredBatchSize.ShouldBe(configured);
            _effectiveBatchSize.ShouldBe(effective);
        }

        public void GivenSeparateInboxAndOutboxContracts()
        {
            _services.AddSingleton<ICommandHandler<Accept>>(_handlers);
            _services.AddSingleton<ICommandHandler<Dispatch>>(_handlers);
            _services.AddSingleton<IEventHandler<Notice>>(_handlers);
            _services.AddRoute66(routes => routes.UseInbox(options =>
            {
                options.For<Accept>();
                options.UseInMemoryStore();
            }));
            _services.AddRoute66(routes =>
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
        }

        public async Task WhenEachCommandIsDeliveredTwice(string messageId)
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            var router = provider.GetRequiredService<ICommandRouter>();
            for (var i = 0; i < 2; i++)
            {
                using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "conversation", null));
                await router.SendAsync(new Accept());
                await router.SendAsync(new Dispatch());
            }
        }

        public void ThenOnlyTheInboxNotificationIsPublishedInline() =>
            _handlers.Steps.ShouldBe(new[] { "inbox", "notice", "accepted", "outbox", "dispatched", "notice" });

        public void GivenAnUnavailableInbox() => _services.AddRoute66(ConfigureUnavailableInbox);

        private void ConfigureUnavailableInbox(Route66Builder routes)
        {
            _store.Unavailable = true;
            routes.UseInbox(options =>
            {
                options.UseStore(_store).EnsureCreated();
            });
            routes.UseDirect(direct =>
            {
                direct.Send<Accept>();
                direct.Publish<Notice>();
            });
        }

        public void GivenATransientCommandHandler()
        {
            _services.AddTransient<ICommandHandler<Accept>>(_ =>
            {
                _activations++;
                return new Recorders();
            });
        }

        public async Task WhenTheCommandIsRetriedAndDuplicatedAfterRecovery(string messageId)
        {
            await using var provider = _services.BuildServiceProvider();
            var router = provider.GetRequiredService<ICommandRouter>();
            using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "id", null));
            (await Record.ExceptionAsync(() => router.SendAsync(new Accept()))).ShouldBeOfType<IOException>();
            _activations.ShouldBe(0);

            _store.Unavailable = false;
            await router.SendAsync(new Accept());
            await router.SendAsync(new Accept());
        }

        public void ThenOnlyTheSuccessfulDeliveryConstructsTheHandler()
        {
            _activations.ShouldBe(1);
            _store.Initializations.ShouldBe(2);
        }

        public void GivenAnEventSubscriberWithoutAnInbox()
        {
            _services.AddSingleton<IEventHandler<Notice>>(_handlers);
            _services.AddRoute66(r => r.UseDirect(d => d.Publish<Notice>()));
        }

        public async Task WhenPublishingThroughProvidersBuiltBeforeAndAfterRegistration(string messageId)
        {
            await using var before = _services.BuildServiceProvider();
            _services.AddRoute66(r => r.UseInbox(o => o.UseInMemoryStore()));
            await using var after = _services.BuildServiceProvider();
            _services.Clear();

            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "id", null));
            for (var i = 0; i < 2; i++)
            {
                await before.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
                await after.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
            }
        }

        public void ThenOnlyTheSecondProviderSuppressesTheDuplicate() => _handlers.Steps.Count.ShouldBe(3);

        public void GivenTheLastSubscriberWasRemoved()
        {
            var store = new InMemoryInboxStore();
            _services.AddSingleton<IEventHandler<Notice>>(_handlers);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct => direct.Publish<Notice>());
                routes.UseInbox(options => options.UseStore(store));
            });
            _services.RemoveAll<IEventHandler<Notice>>();
        }

        public async Task WhenTheNoticeIsPublishedBeforeAndAfterRestoringTheSubscriber(string messageId)
        {
            await using (var empty = _services.BuildServiceProvider())
            {
                using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "conversation", null));
                await empty.GetRequiredService<IEventRouter>().PublishAsync(new Notice());
            }
            _handlers.Steps.ShouldBeEmpty();

            _services.AddSingleton<IEventHandler<Notice>>(_handlers);
            await WhenTheNoticeIsPublishedTwice(messageId);
        }

        public void GivenAnExplicitSubscriberCollection()
        {
            _services.AddSingleton<IEnumerable<IEventHandler<Notice>>>(new IEventHandler<Notice>[] { _handlers });
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct => direct.Publish<Notice>());
                routes.UseInbox(options => options.UseInMemoryStore());
            });
        }

        public async Task WhenTheNoticeIsPublishedTwice(string messageId)
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            var router = provider.GetRequiredService<IEventRouter>();
            using var incoming = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "conversation", null));
            await router.PublishAsync(new Notice());
            await router.PublishAsync(new Notice());
            if (provider.GetService<ISagaStateStore>() is { } store)
            {
                _noticeSaga = await store.FindAsync("notices", "notice");
            }
        }

        public void ThenTheSubscriberReceivesOneNotice() => _handlers.Steps.ShouldHaveSingleItem().ShouldBe("notice");

        private StoredSagaState? _noticeSaga;
        private StoredSagaState? _orderSaga;

        public void GivenAnOrdinarySubscriberAddedAfterASaga()
        {
            _services.AddRoute66(routes =>
            {
                routes.UseInbox(o => o.UseInMemoryStore());
                routes.UseDirect(d => d.Publish<Notice>());
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<NoticeWorkflow, State>().Named("notices").StartsWith<Notice>(_ => "notice");
                });
            });
            _services.AddSingleton<IEventHandler<Notice>>(_handlers);
        }

        public void ThenTheNoticeSagaStarts() => _noticeSaga.ShouldNotBeNull();

        public void GivenAnUnavailableInboxWithOnlySagaHandlers() =>
            _services.AddRoute66(routes =>
            {
                ConfigureUnavailableInbox(routes);
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<Workflow, State>().Named("orders").StartsWith<Accept>(_ => "order");
                    sagas.Add<NoticeWorkflow, State>().Named("notices").StartsWith<Notice>(_ => "notice");
                });
            });

        public async Task WhenDeliveringSagaMessagesAndAnUnsubscribedEvent()
        {
            await using var provider = _services.BuildServiceProvider();
            var router = provider.GetRequiredService<IRoute66Router>();
            await router.SendAsync(new Accept());
            await router.PublishAsync(new Notice());
            await provider.GetRequiredService<HandlerRunner>().RunEventHandlersAsync(new Unsubscribed(), MessageMetadata.ForNewMessage());
            var store = provider.GetRequiredService<ISagaStateStore>();
            _orderSaga = await store.FindAsync("orders", "order");
            _noticeSaga = await store.FindAsync("notices", "notice");
        }

        public void ThenBothSagasStartWithoutInitializingTheInbox()
        {
            _orderSaga.ShouldNotBeNull();
            ThenTheNoticeSagaStarts();
            _store.Initializations.ShouldBe(0);
        }

        public void GivenAnInboxWithScheduledCleanup()
        {
            _services.AddSingleton<TimeProvider>(new CleanupClock());
            _services.AddRoute66(routes => routes.UseInbox(o =>
            {
                o.UseStore(_store);
                o.Retention = TimeSpan.FromHours(4);
                o.CleanupInterval = TimeSpan.FromHours(1);
                o.BatchSize = 12;
            }));
        }

        public async Task WhenStoppingTheWorkerDuringTheDelay()
        {
            await using var provider = _services.BuildServiceProvider();
            _owner = provider.GetRequiredService<InboxMaintenance>().Owner;
            var probe = provider.GetServices<IWorkProbe>().ShouldHaveSingleItem();
            (await probe.ReadAsync(DateTimeOffset.UtcNow, default)).ShouldBeNull();
            _store.Initializations.ShouldBe(0);
            var status = provider.GetServices<IWorkerProbe>().ShouldHaveSingleItem();
            status.Interval.ShouldBe(TimeSpan.FromHours(1));
            status.Read().LastSuccess.ShouldBeNull();
            var worker = provider.GetServices<IHostedService>().ShouldHaveSingleItem();
            await worker.StartAsync(default);
            try
            {
                _batch = await _store.Purged.Task.WaitAsync(TimeSpan.FromSeconds(5));
                // The store signals on entry. Stop only once the worker has recorded
                // success and scheduled the next sweep, so cancellation cannot abort the purge.
                var clock = (CleanupClock)provider.GetRequiredService<TimeProvider>();
                (await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(status.Interval);
            }
            finally
            {
                await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            }
            var sample = status.Read();
            sample.LastSuccess.ShouldNotBeNull();
            sample.LastProgress.ShouldBeNull();
            sample.Attempts.ShouldBe(1);
        }

        public void ThenTheWorkerPurgedOnePageForTheConfiguredOwner() =>
            _batch.ShouldBe((_owner, TimeSpan.FromHours(4), 12));
    }

    private sealed class CleanupClock : TimeProvider
    {
        public TaskCompletionSource<TimeSpan> DelayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            DelayStarted.TrySetResult(dueTime);
            return timer;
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
