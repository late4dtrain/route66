using System.Collections.Concurrent;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Inbox.Tests.Fixtures;

public class HandlerInboxFixture
{
    private readonly Recorder _recorder = new();
    private readonly ManualClock _clock = new();
    private readonly List<ServiceProvider> _providers = new();
    private ServiceProvider _orders = null!;
    private ServiceProvider _replica = null!;
    private ServiceProvider _billing = null!;
    private Exception? _failure;
    private string[] _firstSteps = null!;
    private CancellationTokenSource? _cancellation;

    public async Task DisposeProvidersAsync()
    {
        _cancellation?.Dispose();
        foreach (var provider in _providers)
        {
            await provider.DisposeAsync();
        }
    }

    public void GivenTheSelectedContracts(Selection selection) => _orders = Build(selection);

    public async Task WhenTheCommandAndEventAreEachDeliveredTwice()
    {
        for (var i = 0; i < 2; i++)
        {
            await PlaceAsync(_orders);
            await PublishAsync(_orders);
        }
    }

    public void ThenTheCommandRan(int times) => _recorder.Handlers.Count.ShouldBe(times);

    public void AndBothSubscribersRan(int times)
    {
        _recorder.Steps.Count(step => step == "placed").ShouldBe(times);
        _recorder.Steps.Count(step => step == "projected").ShouldBe(times);
    }

    public void GivenTheOrderSendsInlineAndFailsOnce()
    {
        _recorder.OnPlace = async (context, router, token) =>
        {
            _recorder.Steps.Enqueue("begin");
            await context.SendAsync(new Reserve(), token);
            await Task.Yield();
            await router.PublishAsync(new Placed(), token);
            _recorder.Steps.Enqueue("return");
            if (_recorder.Handlers.Count == 1)
            {
                throw new IOException("Abort the first delivery");
            }
        };
        _orders = Build();
    }

    public void GivenANestedCommandReusesTheOrdersId()
    {
        _recorder.OnPlace = async (context, router, token) =>
        {
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(context.MessageId, "conversation", null));
            await router.SendAsync(new Reserve(), token);
        };
        _orders = Build(Selection.All);
    }

    public void GivenTheOrderCancelsDuringHandling(bool handlerObservesCancellation)
    {
        _cancellation = new CancellationTokenSource();
        _recorder.OnPlace = (_, _, token) =>
        {
            _cancellation.Cancel();
            if (handlerObservesCancellation)
            {
                token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };
        _orders = Build();
    }

    public async Task WhenPlacingTheFailingOrder()
    {
        _cancellation ??= new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _failure = await Record.ExceptionAsync(() => PlaceAsync(_orders, token: _cancellation.Token));
        _firstSteps = _recorder.Steps.ToArray();
    }

    public async Task AndRedeliveringTheOrderTwice()
    {
        await PlaceAsync(_orders);
        await PlaceAsync(_orders);
    }

    public Task AndRedeliveringTwiceWithAHealthyHandler()
    {
        _recorder.OnPlace = null;
        return AndRedeliveringTheOrderTwice();
    }

    public void ThenTheFailedAttemptAlreadySentItsMessages()
    {
        _failure.ShouldBeOfType<IOException>();
        _firstSteps.ShouldBe(new[] { "begin", "reserved", "placed", "projected", "return" });
    }

    public void AndOnlyTheSuccessfulAttemptIsRemembered()
    {
        _recorder.Steps.ShouldBe(_firstSteps.Concat(_firstSteps));
        _recorder.Handlers.Count.ShouldBe(2);
    }

    public void ThenTheNestedDeliveryWasRejectedWithoutWaiting()
    {
        _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("nested delivery", Case.Sensitive);
        _firstSteps.ShouldBeEmpty();
    }

    public void ThenTheOrderWasCancelled() => _failure.ShouldBeAssignableTo<OperationCanceledException>();

    public void AndTheOrderRanTwice() => _recorder.Handlers.Count.ShouldBe(2);

    public void GivenTheLastSubscriberFailsOnce()
    {
        _orders = Build(Selection.Events);
        _recorder.FailProjectionOnce = true;
    }

    public async Task WhenPublishingAndRedeliveringTheEvent()
    {
        _failure = await Record.ExceptionAsync(() => PublishAsync(_orders));
        await PublishAsync(_orders);
        await PublishAsync(_orders);
    }

    public void ThenTheWholeSubscriberListRunsAgainOnce()
    {
        _failure.ShouldBeOfType<IOException>();
        _recorder.Steps.ShouldBe(new[] { "placed", "projected", "placed", "projected" });
    }

    public void GivenAnOrderThatSucceedsOnItsFirstLocalRetry()
    {
        _recorder.OnPlace = (_, _, _) => _recorder.Handlers.Count == 1
            ? Task.FromException(new IOException("Try again"))
            : Task.CompletedTask;
        _orders = Build(retry: true);
    }

    public async Task WhenDeliveringTheOrderTwice()
    {
        await PlaceAsync(_orders).WaitAsync(TimeSpan.FromSeconds(5));
        await PlaceAsync(_orders);
    }

    public void ThenTheRetryUsedAFreshHandler()
    {
        var handlers = _recorder.Handlers.ToArray();
        handlers.Length.ShouldBe(2);
        handlers[0].ShouldNotBeSameAs(handlers[1]);
    }

    public void AndAllHandlersSawTheOriginalId() =>
        _recorder.Handlers.ShouldAllBe(handler => handler.MessageId == "order-1");

    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _broker;
    private bool _contenderCompleted;
    private int _handlersBeforeRelease;
    private int _handlersAfterCommit;

    private void BlockFirstOrder(bool rollback)
    {
        _recorder.OnPlace = async (_, _, token) =>
        {
            if (_entered.TrySetResult())
            {
                await _release.Task.WaitAsync(token);
                if (rollback)
                {
                    throw new IOException("Abort first reservation");
                }
            }
        };
    }

    public void GivenTwoReplicasAndABlockedOrder(bool broker, bool rollback)
    {
        _broker = broker;
        var store = new InMemoryInboxStore(_clock);
        _orders = Build(shared: store);
        _replica = Build(shared: store);
        BlockFirstOrder(rollback);
    }

    public void GivenABlockedOrder()
    {
        _orders = Build();
        BlockFirstOrder(false);
    }

    public async Task WhenTheReplicaCompetesForTheReceipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task DeliverAsync(ServiceProvider provider) => _broker
            ? ReceiveOrderAsync(provider, "urn:shop", timeout.Token)
            : PlaceAsync(provider, token: timeout.Token);

        var original = DeliverAsync(_orders);
        Task contender;
        try
        {
            await _entered.Task.WaitAsync(timeout.Token);
            contender = DeliverAsync(_replica);
            _contenderCompleted = contender.IsCompleted;
            _handlersBeforeRelease = _recorder.Handlers.Count;
        }
        finally
        {
            _release.TrySetResult();
        }

        _failure = await Record.ExceptionAsync(() => original);
        await contender.WaitAsync(timeout.Token);
        await DeliverAsync(_orders);
    }

    public void ThenTheReplicaWaitedForTheOriginal()
    {
        _contenderCompleted.ShouldBeFalse();
        _handlersBeforeRelease.ShouldBe(1);
    }

    public void AndTheReplicaRanOnlyAfterRollback(bool rollback)
    {
        if (rollback)
        {
            _failure.ShouldBeOfType<IOException>();
        }
        else
        {
            _failure.ShouldBeNull();
        }

        _recorder.Handlers.Count.ShouldBe(rollback ? 2 : 1);
    }

    public async Task WhenCancellingAWaitingDuplicate()
    {
        using var cancellation = new CancellationTokenSource();
        var original = PlaceAsync(_orders);
        try
        {
            await _entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var duplicate = PlaceAsync(_orders, token: cancellation.Token);
            cancellation.Cancel();
            _failure = await Record.ExceptionAsync(() => duplicate.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _release.TrySetResult();
        }

        await original;
        _handlersAfterCommit = _recorder.Handlers.Count;
        await PlaceAsync(_orders);
    }

    public void ThenOnlyTheWaitingDeliveryWasCancelled()
    {
        _failure.ShouldBeAssignableTo<OperationCanceledException>();
        _handlersAfterCommit.ShouldBe(1);
    }

    public void AndTheOriginalReceiptStillSuppressesRedelivery() => _recorder.Handlers.ShouldHaveSingleItem();

    public void GivenTwoOrderReplicasAndBillingShareOneStore()
    {
        var store = new InMemoryInboxStore(_clock);
        _orders = Build(shared: store);
        _replica = Build(shared: store);
        _billing = Build(shared: store, source: "urn:billing");
    }

    public async Task WhenEachReceivesTheSameIdDirectlyAndFromTwoProducers()
    {
        foreach (var provider in new[] { _orders, _replica, _billing })
        {
            await PlaceAsync(provider);
            await ReceiveOrderAsync(provider, "urn:shop:a");
            await ReceiveOrderAsync(provider, "urn:shop:b");
        }
    }

    private readonly StaleCache _cache = new();
    private readonly List<ReceiveResult> _receivedOrders = new();
    private ReceiveResult _unselected = null!;
    private ReceivedMessageProcessor _processor = null!;
    private int _initialCalls;
    private int _readsAfterOrders;
    private int _writesAfterOrders;
    private int _purged;

    public void GivenOnlyOrdersUseTheInboxAndTheCacheAlwaysHits()
    {
        _orders = Build(Selection.Orders);
        _processor = Processor(_orders, _cache);
    }

    public async Task WhenReceivingAnOrderTwiceAndAgainAfterExpiry()
    {
        var order = Envelope("order-1", "urn:shop", "place");
        _receivedOrders.Add(await _processor.ProcessAsync(order));
        _receivedOrders.Add(await _processor.ProcessAsync(order));
        _initialCalls = _recorder.Handlers.Count;
        _clock.Advance(TimeSpan.FromHours(2));
        _purged = await _orders.GetRequiredService<InboxMaintenance>().PurgeAsync();
        _receivedOrders.Add(await _processor.ProcessAsync(order));
        _readsAfterOrders = _cache.Reads;
        _writesAfterOrders = _cache.Writes;
    }

    public async Task AndReceivingAnUnselectedCommand() =>
        _unselected = await _processor.ProcessAsync(Envelope("reserve-1", "urn:shop", "reserve"));

    public void ThenTheOrderUsedOnlyTheInbox()
    {
        _receivedOrders.ShouldAllBe(result => result.IsHandled);
        _initialCalls.ShouldBe(1);
        _purged.ShouldBe(1);
        _recorder.Handlers.Count.ShouldBe(2);
        _readsAfterOrders.ShouldBe(0);
        _writesAfterOrders.ShouldBe(0);
    }

    public void AndTheCacheSkippedOnlyTheUnselectedCommand()
    {
        _unselected.IsHandled.ShouldBeTrue();
        _cache.Reads.ShouldBe(1);
        _cache.Writes.ShouldBe(0);
        _recorder.Steps.ShouldBeEmpty();
    }

    private readonly List<int> _directAnswers = new();
    private readonly List<ReceiveResult> _replies = new();

    public void GivenAllCommandsAndEventsUseTheInbox() => _orders = Build(Selection.All);

    public async Task WhenRepeatingAQueryOverDirectAndTheBroker()
    {
        var router = _orders.GetRequiredService<IQueryRouter>();
        var processor = Processor(_orders);
        for (var i = 0; i < 2; i++)
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("query-1", "conversation", null));
            _directAnswers.Add(await router.QueryAsync<Pass, int>(new Pass()));
        }

        var query = Envelope("query-1", "urn:guest", "pass");
        _replies.Add(await processor.ProcessAsync(query));
        _replies.Add(await processor.ProcessAsync(query));
    }

    public void ThenBothDirectQueriesReturnedFreshAnswers() => _directAnswers.ShouldBe(new[] { 1, 2 });

    public void AndBothBrokerRepliesCorrelateToTheQuery()
    {
        _replies.Count.ShouldBe(2);
        for (var i = 0; i < _replies.Count; i++)
        {
            _replies[i].IsHandled.ShouldBeTrue();
            var reply = _replies[i].Answer.ShouldBeOfType<MessageEnvelope>();
            reply.CausationId.ShouldBe("query-1");
            JsonSerializer.Deserialize<int>(reply.Data.Span).ShouldBe(i + 3);
        }
    }

    private InMemoryInboxStore _store = null!;
    private ICommittedReceiptLookup _lookup = null!;
    private readonly List<bool> _visibility = new();
    private readonly TimeSpan _retention = TimeSpan.FromHours(1);
    private bool _visibleAfterPurge;

    public void GivenAnEmptyInMemoryStore()
    {
        _store = new InMemoryInboxStore(_clock);
        _lookup = _store;
    }

    public async Task WhenLookingUpTheReceiptBeforeDuringAndAfterCommit()
    {
        _visibility.Add(await _lookup.IsCommittedAsync("orders", "one", default));
        await using (var transaction = await _store.BeginAsync("orders", "one", default))
        {
            transaction.ShouldNotBeNull();
            _visibility.Add(await _lookup.IsCommittedAsync("orders", "one", default));
            await transaction.CommitAsync(default);
        }

        _clock.Advance(_retention);
        _visibility.Add(await _lookup.IsCommittedAsync("orders", "one", default));
        _visibility.Add(await _lookup.IsCommittedAsync("other", "one", default));
        _visibility.Add(await _lookup.IsCommittedAsync("orders", "other", default));
    }

    public async Task AndPurgingAtTheRetentionLimit()
    {
        _purged = await _store.PurgeAsync("orders", _retention, 1, default);
        _visibleAfterPurge = await _lookup.IsCommittedAsync("orders", "one", default);
    }

    public void ThenOnlyTheExactCommittedReceiptWasVisible() =>
        _visibility.ShouldBe(new[] { false, false, true, false, false });

    public void AndTheReadsDidNotExtendRetention()
    {
        _purged.ShouldBe(1);
        _visibleAfterPurge.ShouldBeFalse();
    }

    private readonly List<int> _pageSizes = new();
    private int _callsBeforeExpiredOrder;

    public async Task GivenTwoOrdersAndABillingReceipt()
    {
        var store = new InMemoryInboxStore(_clock);
        _orders = Build(shared: store);
        _billing = Build(shared: store, source: "urn:billing");
        await PlaceAsync(_orders);
        await PlaceAsync(_orders, "order-2");
        await PlaceAsync(_billing);
    }

    public async Task WhenPurgingOneOrderAtATimeAfterExpiry()
    {
        var maintenance = _orders.GetRequiredService<InboxMaintenance>();
        _pageSizes.Add(await maintenance.PurgeAsync());
        _clock.Advance(TimeSpan.FromHours(2));
        await PlaceAsync(_orders, "recent");
        _pageSizes.Add(await maintenance.PurgeAsync());
        _pageSizes.Add(await maintenance.PurgeAsync());
        _pageSizes.Add(await maintenance.PurgeAsync());
    }

    public async Task AndRedeliveringRecentForeignAndExpiredOrders()
    {
        await PlaceAsync(_orders, "recent");
        await PlaceAsync(_billing);
        _callsBeforeExpiredOrder = _recorder.Handlers.Count;
        await PlaceAsync(_orders);
    }

    public void ThenOnlyTheExpiredOrdersWerePurged() => _pageSizes.ShouldBe(new[] { 0, 1, 1, 0 });

    public void AndOnlyAnExpiredOrderRanAgain()
    {
        _callsBeforeExpiredOrder.ShouldBe(4);
        _recorder.Handlers.Count.ShouldBe(5);
    }

    private static async Task PlaceAsync(IServiceProvider provider, string id = "order-1", CancellationToken token = default)
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(), token);
    }

    private static async Task PublishAsync(IServiceProvider provider)
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata("event-1", "conversation", null));
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Placed());
    }

    private static ReceivedMessageProcessor Processor(IServiceProvider provider, IHandledMessageStore? cache = null) => new(
        new Dictionary<string, Type> { ["place"] = typeof(PlaceOrder), ["reserve"] = typeof(Reserve), ["pass"] = typeof(Pass) },
        new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);

    private static MessageEnvelope Envelope(string id, string source, string type) =>
        new(id, source, type, DateTimeOffset.UtcNow, "application/json", "conversation", null, "{}"u8.ToArray());

    private static async Task ReceiveOrderAsync(IServiceProvider provider, string source, CancellationToken token = default)
    {
        var result = await Processor(provider).ProcessAsync(Envelope("order-1", source, "place"), token);
        result.IsHandled.ShouldBeTrue();
    }

    public enum Selection { None, Orders, Events, All }

    private ServiceProvider Build(Selection selection = Selection.Orders, InMemoryInboxStore? shared = null,
        string source = "urn:orders", bool retry = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_recorder);
        services.AddScoped<ICommandHandler<PlaceOrder>, OrderHandler>();
        services.AddSingleton<ICommandHandler<Reserve>>(_recorder);
        services.AddSingleton<IEventHandler<Placed>>(_recorder);
        services.AddScoped<IEventHandler<Placed>, Projection>();
        services.AddSingleton<IQueryHandler<Pass, int>>(_recorder);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(source);
            routes.UseDirect(direct =>
            {
                direct.Send<PlaceOrder>();
                direct.Send<Reserve>();
                direct.Publish<Placed>();
                direct.Query<Pass>();
            });
            if (retry)
            {
                routes.UseRecoverability<PlaceOrder>(options =>
                {
                    options.InitialDelay = TimeSpan.Zero;
                    options.MaxRetries = 1;
                });
            }
            if (selection != Selection.None)
            {
                routes.UseInbox(options =>
                {
                    if (selection == Selection.Orders)
                    {
                        options.For<PlaceOrder>();
                    }
                    if (selection == Selection.Events)
                    {
                        options.For<Placed>();
                    }
                    if (shared is null)
                    {
                        options.UseInMemoryStore();
                    }
                    else
                    {
                        options.UseStore(shared);
                    }
                    options.EnsureCreated = true;
                    options.Retention = TimeSpan.FromHours(1);
                    options.BatchSize = 1;
                });
            }
        });
        var provider = services.BuildServiceProvider(validateScopes: true);
        _providers.Add(provider);
        return provider;
    }

    public sealed record PlaceOrder : ICommand;
    public sealed record Reserve : ICommand;
    public sealed record Placed : IEvent;
    public sealed record Pass : IQuery<int>;

    private sealed class StaleCache : IHandledMessageStore
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(true);
        }

        public Task RememberAsync(string messageId, CancellationToken cancellationToken = default)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class OrderHandler(Recorder recorder, IRoute66Router router) : ICommandHandler<PlaceOrder>
    {
        public string? MessageId { get; private set; }

        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
        {
            MessageId = context.MessageId;
            recorder.Handlers.Enqueue(this);
            return recorder.OnPlace?.Invoke(context, router, token) ?? Task.CompletedTask;
        }
    }

    private sealed class Projection(Recorder recorder) : IEventHandler<Placed>
    {
        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            recorder.Steps.Enqueue("projected");
            if (recorder.FailProjectionOnce)
            {
                recorder.FailProjectionOnce = false;
                throw new IOException("Projection failed");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class Recorder : ICommandHandler<Reserve>, IEventHandler<Placed>, IQueryHandler<Pass, int>
    {
        private int _queryCount;
        public ConcurrentQueue<OrderHandler> Handlers { get; } = new();
        public ConcurrentQueue<string> Steps { get; } = new();
        public Func<IMessageContext<PlaceOrder>, IRoute66Router, CancellationToken, Task>? OnPlace { get; set; }
        public bool FailProjectionOnce { get; set; }

        public Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token)
        {
            Steps.Enqueue("reserved");
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            Steps.Enqueue("placed");
            return Task.CompletedTask;
        }

        public Task<int> HandleAsync(IQueryContext<Pass> context, CancellationToken token) =>
            Task.FromResult(++_queryCount);
    }
}
