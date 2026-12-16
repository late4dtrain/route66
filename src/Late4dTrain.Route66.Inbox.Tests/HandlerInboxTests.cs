using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public class HandlerInboxTests
{
    private readonly Recorder _recorder = new();
    private readonly ManualClock _clock = new();

    [Theory]
    [InlineData(Selection.None, 2, 2)]
    [InlineData(Selection.Orders, 1, 2)]
    [InlineData(Selection.Events, 2, 1)]
    [InlineData(Selection.All, 1, 1)]
    public async Task OnlySelectedCommandsAndEvents_AreDeduplicated(Selection selection, int orders, int events)
    {
        await using var provider = Build(selection);

        for (var i = 0; i < 2; i++)
        {
            await PlaceAsync(provider);
            await PublishAsync(provider);
        }

        _recorder.Handlers.Should().HaveCount(orders);
        Assert.Equal(events, _recorder.Steps.Count(step => step == "placed"));
        Assert.Equal(events, _recorder.Steps.Count(step => step == "projected"));
    }

    [Fact]
    public async Task SendsAndPublishesRunImmediately_EvenWhenTheParentReceiptRollsBack()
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
        await using var provider = Build();

        await Assert.ThrowsAsync<IOException>(() => PlaceAsync(provider));
        var expected = new[] { "begin", "reserved", "placed", "projected", "return" };
        Assert.Equal(expected, _recorder.Steps);
        await PlaceAsync(provider);
        await PlaceAsync(provider);

        Assert.Equal(expected.Concat(expected), _recorder.Steps);
        _recorder.Handlers.Should().HaveCount(2);
    }

    [Fact]
    public async Task NestedDirectDeliveryCannotWaitOnItsOwnReceipt()
    {
        _recorder.OnPlace = async (context, router, token) =>
        {
            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(context.MessageId, "conversation", null));
            await router.SendAsync(new Reserve(), token);
        };
        await using var provider = Build(Selection.All);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PlaceAsync(provider, token: timeout.Token));
        Assert.Contains("nested delivery", failure.Message);
        Assert.Empty(_recorder.Steps);

        _recorder.OnPlace = null;
        await PlaceAsync(provider);
        await PlaceAsync(provider);
        Assert.Equal(2, _recorder.Handlers.Count);
    }

    [Fact]
    public async Task AFailedSubscriber_ReleasesTheReceiptForTheWholeEvent()
    {
        await using var provider = Build(Selection.Events);
        _recorder.FailProjectionOnce = true;

        await Assert.ThrowsAsync<IOException>(() => PublishAsync(provider));
        await PublishAsync(provider);
        await PublishAsync(provider);

        Assert.Equal(new[] { "placed", "projected", "placed", "projected" }, _recorder.Steps);
    }

    [Fact]
    public async Task ALocalRetry_GetsANewAttemptBeforeTheReceiptIsCommitted()
    {
        _recorder.OnPlace = (_, _, _) => _recorder.Handlers.Count == 1
            ? Task.FromException(new IOException("Try again"))
            : Task.CompletedTask;
        await using var provider = Build(retry: true);

        await PlaceAsync(provider).WaitAsync(TimeSpan.FromSeconds(5));
        await PlaceAsync(provider);

        var handlers = _recorder.Handlers.ToArray();
        handlers.Should().HaveCount(2);
        Assert.NotSame(handlers[0], handlers[1]);
        Assert.All(handlers, handler => Assert.Equal("order-1", handler.MessageId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringHandling_DoesNotLeaveAReceipt(bool handlerObservesCancellation)
    {
        using var cancellation = new CancellationTokenSource();
        _recorder.OnPlace = (_, _, token) =>
        {
            cancellation.Cancel();
            if (handlerObservesCancellation)
            {
                token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };
        await using var provider = Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlaceAsync(provider, token: cancellation.Token));
        _recorder.OnPlace = null;
        await PlaceAsync(provider);
        await PlaceAsync(provider);

        _recorder.Handlers.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConcurrentReplicas_RunTheWaitingDeliveryOnlyIfTheFirstRollsBack(bool broker, bool rollback)
    {
        var store = new InMemoryInboxStore(_clock);
        await using var first = Build(shared: store);
        await using var second = Build(shared: store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _recorder.OnPlace = async (_, _, token) =>
        {
            if (entered.TrySetResult())
            {
                await release.Task.WaitAsync(token);
                if (rollback)
                {
                    throw new IOException("Abort first reservation");
                }
            }
        };

        Task DeliverAsync(ServiceProvider provider) => broker
            ? ReceiveOrderAsync(provider, "urn:shop", timeout.Token)
            : PlaceAsync(provider, token: timeout.Token);

        var original = DeliverAsync(first);
        await entered.Task.WaitAsync(timeout.Token);
        var contender = DeliverAsync(second);
        try
        {
            Assert.False(contender.IsCompleted);
            Assert.Single(_recorder.Handlers);
        }
        finally
        {
            release.SetResult();
        }

        if (rollback)
        {
            await Assert.ThrowsAsync<IOException>(() => original);
        }
        else
        {
            await original;
        }
        await contender.WaitAsync(timeout.Token);
        await DeliverAsync(first);
        _recorder.Handlers.Should().HaveCount(rollback ? 2 : 1);
    }

    [Fact]
    public async Task CancellingAWaitingDuplicate_CannotRemoveTheActiveReservation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recorder.OnPlace = async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        await using var provider = Build();
        using var cancellation = new CancellationTokenSource();
        var original = PlaceAsync(provider);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var duplicate = PlaceAsync(provider, token: cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => duplicate.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.SetResult();
        }

        await original;
        await PlaceAsync(provider);
        Assert.Single(_recorder.Handlers);
    }

    [Fact]
    public async Task Receipts_DistinguishApplicationProducerAndDirectDeliveryWithoutACache()
    {
        var store = new InMemoryInboxStore(_clock);
        await using var orders = Build(shared: store);
        await using var replica = Build(shared: store);
        await using var billing = Build(shared: store, source: "urn:billing");

        foreach (var provider in new[] { orders, replica, billing })
        {
            await PlaceAsync(provider);
            await ReceiveOrderAsync(provider, "urn:shop:a");
            await ReceiveOrderAsync(provider, "urn:shop:b");
        }

        _recorder.Handlers.Should().HaveCount(6);
        Assert.All(_recorder.Handlers, handler => Assert.Equal("order-1", handler.MessageId));
    }

    [Fact]
    public async Task StaleCacheEntries_OnlySuppressCommandsOutsideTheInbox()
    {
        await using var provider = Build(Selection.Orders);
        var cache = new StaleCache();
        var processor = Processor(provider, cache);
        var order = Envelope("order-1", "urn:shop", "place");

        Assert.True((await processor.ProcessAsync(order)).IsHandled);
        Assert.True((await processor.ProcessAsync(order)).IsHandled);
        Assert.Single(_recorder.Handlers);

        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await provider.GetRequiredService<InboxMaintenance>().PurgeAsync());
        Assert.True((await processor.ProcessAsync(order)).IsHandled);
        _recorder.Handlers.Should().HaveCount(2);
        Assert.Equal(0, cache.Reads);
        Assert.Equal(0, cache.Writes);

        Assert.True((await processor.ProcessAsync(Envelope("reserve-1", "urn:shop", "reserve"))).IsHandled);
        Assert.Equal(1, cache.Reads);
        Assert.Equal(0, cache.Writes);
        Assert.Empty(_recorder.Steps);
    }

    [Fact]
    public async Task Queries_ReusingAnIdAreAnsweredOnEveryDirectAndBrokerDelivery()
    {
        await using var provider = Build(Selection.All);
        var router = provider.GetRequiredService<IQueryRouter>();
        var processor = Processor(provider);
        for (var number = 1; number <= 2; number++)
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("query-1", "conversation", null));
            Assert.Equal(number, await router.QueryAsync<Pass, int>(new Pass()));
        }

        var query = Envelope("query-1", "urn:guest", "pass");
        for (var number = 3; number <= 4; number++)
        {
            var result = await processor.ProcessAsync(query);
            Assert.True(result.IsHandled);
            var reply = Assert.IsType<MessageEnvelope>(result.Answer);
            Assert.Equal(query.Id, reply.CausationId);
            Assert.Equal(number, JsonSerializer.Deserialize<int>(reply.Data.Span));
        }
    }

    [Fact]
    public async Task InMemoryLookup_SeesOnlyCommittedReceiptsAndDoesNotRefreshRetention()
    {
        var store = new InMemoryInboxStore(_clock);
        ICommittedReceiptLookup lookup = store;
        Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
        await using (var transaction = await store.BeginAsync("orders", "one", default))
        {
            Assert.NotNull(transaction);
            Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
            await transaction.CommitAsync(default);
        }

        var retention = TimeSpan.FromHours(1);
        _clock.Advance(retention);
        Assert.True(await lookup.IsCommittedAsync("orders", "one", default));
        Assert.False(await lookup.IsCommittedAsync("other", "one", default));
        Assert.False(await lookup.IsCommittedAsync("orders", "other", default));
        Assert.Equal(1, await store.PurgeAsync("orders", retention, 1, default));
        Assert.False(await lookup.IsCommittedAsync("orders", "one", default));
    }

    [Fact]
    public async Task Purge_RespectsTheApplicationRetentionAndBatchSize()
    {
        var store = new InMemoryInboxStore(_clock);
        await using var orders = Build(shared: store);
        await using var billing = Build(shared: store, source: "urn:billing");
        var maintenance = orders.GetRequiredService<InboxMaintenance>();
        await PlaceAsync(orders);
        await PlaceAsync(orders, "order-2");
        await PlaceAsync(billing);
        Assert.Equal(0, await maintenance.PurgeAsync());

        _clock.Advance(TimeSpan.FromHours(2));
        await PlaceAsync(orders, "recent");
        Assert.Equal(1, await maintenance.PurgeAsync());
        Assert.Equal(1, await maintenance.PurgeAsync());
        Assert.Equal(0, await maintenance.PurgeAsync());
        await PlaceAsync(orders, "recent");
        await PlaceAsync(billing);
        _recorder.Handlers.Should().HaveCount(4);
        await PlaceAsync(orders);
        _recorder.Handlers.Should().HaveCount(5);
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
        Assert.True(result.IsHandled);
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
        return services.BuildServiceProvider(validateScopes: true);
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
