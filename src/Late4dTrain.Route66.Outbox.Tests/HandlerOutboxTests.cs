using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Outbox.Tests;

public class HandlerOutboxTests
{
    private readonly ManualClock _clock = new();
    private readonly Recorder _recorder = new();

    [Theory]
    [InlineData(Capture.None)]
    [InlineData(Capture.Reviews)]
    public async Task WithoutAMatchingPolicy_DirectMessagesStillRunInline(Capture capture)
    {
        await using var services = Build(async (context, router) =>
        {
            await context.SendAsync(new Reserve("stock"));
            await router.PublishAsync(new Notice("placed"));
            throw new IOException("Handler failed");
        }, capture);

        await Assert.ThrowsAsync<IOException>(() => PlaceAsync(services));

        _recorder.Steps.Should().Equal("begin 1", "stock", "placed");
    }

    [Theory]
    [InlineData(Capture.Orders)]
    [InlineData(Capture.All)]
    public async Task ContextAndInjectedRouter_SnapshotMessagesAndFlushInOrderAfterTheHandlerReturns(Capture capture)
    {
        await using var services = Build(async (context, router) =>
        {
            var notice = new Notice("placed");
            await context.PublishAsync(notice);
            notice.Text = "changed";
            await Task.Yield();
            await router.SendAsync(new Reserve("stock"));
            var price = await context.QueryAsync<GetPrice, int>(new GetPrice());
            await router.PublishAsync(new Notice($"price {price}"));
            await context.SendAsync(new Reserve("shipping"));
        }, capture);

        await PlaceAsync(services);

        _recorder.Steps.Should().Equal("begin 1", "query", "end 1", "placed", "stock", "price 42", "shipping");
        _recorder.Deliveries.Select(delivery => delivery.Id).Should().OnlyHaveUniqueItems();
        _recorder.Deliveries.Should().AllSatisfy(delivery =>
        {
            delivery.Id.Should().NotBeNullOrEmpty().And.NotBe("order-1");
            delivery.Correlation.Should().Be("conversation");
            delivery.Cause.Should().Be("order-1");
        });
        (await DrainAsync(services)).Should().Be(0);
    }

    [Fact]
    public async Task HandlerRetry_DiscardsTheFirstAttemptAndCommitsOnlyTheSuccessfulAttempt()
    {
        await using var services = Build(async (context, router) =>
        {
            var number = _recorder.Handlers.Count;
            await context.SendAsync(new Reserve($"stock {number}"));
            await router.PublishAsync(new Notice($"placed {number}"));
            if (number == 1)
            {
                throw new IOException("Retry this attempt");
            }
        }, retry: true);

        await PlaceAsync(services);
        await PlaceAsync(services);

        _recorder.Handlers.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        _recorder.Steps.Should().Equal("begin 1", "begin 1", "end 1", "stock 2", "placed 2");
        (await DrainAsync(services)).Should().Be(0);
    }

    [Fact]
    public async Task AFailedSend_RetriesAtTheFailedMessageWithItsOriginalIdentityAndNeverReplaysThePrefix()
    {
        _recorder.FailOnceOn = "receipt";
        await using var services = Build(async (context, router) =>
        {
            await context.SendAsync(new Reserve("stock"));
            await router.PublishAsync(new Notice("receipt"));
            await context.SendAsync(new Reserve("shipping"));
        });

        await PlaceAsync(services);

        _recorder.Steps.Should().Equal("begin 1", "end 1", "stock", "receipt");
        var failed = _recorder.Deliveries[1];
        _clock.Advance();
        await DrainAsync(services);

        _recorder.Steps.Should().Equal("begin 1", "end 1", "stock", "receipt", "receipt", "shipping");
        _recorder.Deliveries[2].Should().Be(failed);
        failed.Correlation.Should().Be("conversation");
        failed.Cause.Should().Be("order-1");
        await PlaceAsync(services);
        _recorder.Handlers.Should().ContainSingle();
        _recorder.Deliveries.Should().HaveCount(4);
        (await DrainAsync(services)).Should().Be(0);
    }

    [Fact]
    public async Task ACompletedReceipt_SkipsOnlyTheSameIncomingIdEvenWhenThereWasNothingToSend()
    {
        await using var services = Build();

        await PlaceAsync(services);
        await PlaceAsync(services);
        await PlaceAsync(services, id: "order-2");

        _recorder.Handlers.Should().HaveCount(2);
        _recorder.Deliveries.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedEventSubscriber_RollsBackTheEntireFanOutAndAllowsRedelivery()
    {
        await using var services = Build(capture: Capture.Reviews);
        var router = services.GetRequiredService<IEventRouter>();
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata("review-1", "conversation", null));

        await Assert.ThrowsAsync<IOException>(() => router.PublishAsync(new Review()));
        _recorder.Deliveries.Should().BeEmpty();
        await router.PublishAsync(new Review());
        await router.PublishAsync(new Review());

        _recorder.Steps.Should().Equal("review", "approve", "review", "approve", "stock", "approved");
    }

    [Fact]
    public async Task CancellationBeforeCommit_DropsTheBatchAndDoesNotConsumeTheReceipt()
    {
        using var cancellation = new CancellationTokenSource();
        await using var services = Build(async (context, _) =>
        {
            await context.PublishAsync(new Notice("placed"));
            if (_recorder.Handlers.Count == 1)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlaceAsync(services, token: cancellation.Token));
        _clock.Advance();
        (await DrainAsync(services)).Should().Be(0);
        _recorder.Deliveries.Should().BeEmpty();

        await PlaceAsync(services);
        _recorder.Steps.Should().Equal("begin 1", "begin 1", "end 1", "placed");
    }

    [Fact]
    public async Task MissingOutgoingRoute_RejectsTheAttemptBeforeAnyEarlierMessageEscapes()
    {
        await using var services = Build(async (context, router) =>
        {
            await context.PublishAsync(new Notice("placed"));
            await router.SendAsync(new Unrouted());
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PlaceAsync(services));

        error.Message.Should().Contain(nameof(Unrouted));
        _clock.Advance();
        (await DrainAsync(services)).Should().Be(0);
        _recorder.Deliveries.Should().BeEmpty();
    }

    [Fact]
    public async Task ADirectChildCommand_UsesItsOwnBatchAndCausationAfterTheParentReturns()
    {
        await using var services = Build(async (context, _) =>
        {
            if (context.Message.Number == 1)
            {
                await context.SendAsync(new PlaceOrder(2));
            }
            else
            {
                await Task.Yield();
                await context.PublishAsync(new Notice("child"));
            }
        });

        await PlaceAsync(services);

        _recorder.Steps.Should().Equal("begin 1", "end 1", "begin 2", "end 2", "child");
        var child = _recorder.Handlers[1];
        child.MessageId.Should().NotBe("order-1");
        child.Cause.Should().Be("order-1");
        _recorder.Deliveries.Single().Cause.Should().Be(child.MessageId);
        _recorder.Deliveries.Single().Correlation.Should().Be("conversation");
        (await DrainAsync(services)).Should().Be(0);
    }

    [Fact]
    public async Task BrokerReceipts_IncludeTheProducerAndIgnorePoisonInputBeforeDispatch()
    {
        await using var services = Build((context, _) => context.PublishAsync(new Notice("placed")));
        var processor = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["place"] = typeof(PlaceOrder) },
            new SystemTextJsonMessageSerializer(), services.GetRequiredService<HandlerRunner>());

        Task<ReceiveResult> DeliverAsync(string source, byte[] data) => processor.ProcessAsync(
            new MessageEnvelope("42", source, "place", DateTimeOffset.UtcNow, "application/json", "conversation", null, data));

        (await DeliverAsync("urn:shop:a", "{"u8.ToArray())).IsHandled.Should().BeFalse();
        _recorder.Handlers.Should().BeEmpty();
        var body = JsonSerializer.SerializeToUtf8Bytes(new PlaceOrder(1));
        foreach (var source in new[] { "urn:shop:a", "urn:shop:a", "urn:shop:b", "urn:shop:b" })
        {
            (await DeliverAsync(source, body)).IsHandled.Should().BeTrue();
        }

        _recorder.Handlers.Should().HaveCount(2);
        _recorder.Deliveries.Should().HaveCount(2).And.AllSatisfy(delivery => delivery.Cause.Should().Be("42"));
    }

    [Fact]
    public async Task AFailedSagaEvent_RemainsInTheSagaStoreUntilTheNextSagaStep()
    {
        _recorder.FailOnceOn = "saga";
        await using var services = Build(capture: Capture.All, saga: true);
        var router = services.GetRequiredService<ICommandRouter>();
        var store = services.GetRequiredService<ISagaStateStore>();

        await router.SendAsync(new Open());
        var pending = await store.FindAsync("orders", "one");
        pending!.UnsentMessages.Should().Contain(_recorder.Deliveries.Single().Id);
        _clock.Advance();
        (await DrainAsync(services)).Should().Be(0);
        _recorder.Deliveries.Should().ContainSingle();

        await router.SendAsync(new Close());
        _recorder.Deliveries.Should().HaveCount(2);
        _recorder.Deliveries[1].Should().Be(_recorder.Deliveries[0]);
        (await store.FindAsync("orders", "one")).Should().BeNull();
    }

    private static async Task PlaceAsync(ServiceProvider services, string id = "order-1", CancellationToken token = default)
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", "parent"));
        await services.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(1), token);
    }

    private static Task<int> DrainAsync(ServiceProvider services) =>
        services.GetRequiredService<OutboxDispatcher>().DrainAsync();

    public enum Capture { None, Orders, Reviews, All }

    private ServiceProvider Build(Func<IMessageContext<PlaceOrder>, IRoute66Router, Task>? handle = null,
        Capture capture = Capture.Orders, bool retry = false, bool saga = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_recorder);
        services.AddScoped<ICommandHandler<PlaceOrder>>(provider =>
            new PlaceHandler(_recorder, provider.GetRequiredService<IRoute66Router>(), handle));
        services.AddSingleton<ICommandHandler<Reserve>>(_recorder);
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddSingleton<IQueryHandler<GetPrice, int>>(_recorder);
        services.AddTransient<IEventHandler<Review>, Reviewer>();
        services.AddTransient<IEventHandler<Review>, Approver>();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseDirect(direct =>
            {
                direct.Send<PlaceOrder>();
                direct.Send<Reserve>();
                direct.Publish<Notice>();
                direct.Publish<Review>();
                direct.Query<GetPrice>();
                if (saga)
                {
                    direct.Send<Open>();
                    direct.Send<Close>();
                }
            });
            if (retry)
            {
                routes.UseRecoverability<PlaceOrder>(options =>
                {
                    options.MaxRetries = 1;
                    options.InitialDelay = TimeSpan.Zero;
                });
            }
            if (saga)
            {
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<OrderSaga, SagaState>().Named("orders")
                        .StartsWith<Open>(_ => "one")
                        .EndsWith<Close>(_ => "one");
                });
            }
            if (capture != Capture.None)
            {
                routes.UseOutbox(options =>
                {
                    if (capture == Capture.Orders)
                    {
                        options.For<PlaceOrder>();
                    }
                    if (capture == Capture.Reviews)
                    {
                        options.For<Review>();
                    }
                    options.UseInMemoryStore();
                    options.RetryDelay = TimeSpan.FromMilliseconds(1);
                });
            }
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromMinutes(1);
    }

    public sealed record PlaceOrder(int Number) : ICommand;
    public sealed record Reserve(string Text) : ICommand;
    public sealed record Review : IEvent;
    public sealed record GetPrice : IQuery<int>;
    public sealed record Unrouted : ICommand;
    public sealed class Notice(string text) : IEvent
    {
        public string Text { get; set; } = text;
    }

    private sealed class PlaceHandler(Recorder recorder, IRoute66Router router,
        Func<IMessageContext<PlaceOrder>, IRoute66Router, Task>? handle) : ICommandHandler<PlaceOrder>
    {
        public string MessageId { get; private set; } = "";
        public string? Cause { get; private set; }

        public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
        {
            recorder.Handlers.Add(this);
            recorder.Steps.Add($"begin {context.Message.Number}");
            MessageId = context.MessageId;
            Cause = context.CausationId;
            if (handle is not null)
            {
                await handle(context, router);
            }
            recorder.Steps.Add($"end {context.Message.Number}");
        }
    }

    private sealed class Reviewer(Recorder recorder) : IEventHandler<Review>
    {
        public Task HandleAsync(IMessageContext<Review> context, CancellationToken token)
        {
            recorder.Steps.Add("review");
            return context.SendAsync(new Reserve("stock"), token);
        }
    }

    private sealed class Approver(Recorder recorder) : IEventHandler<Review>
    {
        public async Task HandleAsync(IMessageContext<Review> context, CancellationToken token)
        {
            recorder.Steps.Add("approve");
            await context.PublishAsync(new Notice("approved"), token);
            if (recorder.Steps.Count(step => step == "approve") == 1)
            {
                throw new IOException("Cannot approve yet");
            }
        }
    }

    private sealed record Delivery(string Text, string Id, string Correlation, string? Cause);

    private sealed class Recorder : ICommandHandler<Reserve>, IEventHandler<Notice>, IQueryHandler<GetPrice, int>
    {
        public List<string> Steps { get; } = new();
        public List<PlaceHandler> Handlers { get; } = new();
        public List<Delivery> Deliveries { get; } = new();
        public string? FailOnceOn { get; set; }

        public Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token) => Record(context.Message.Text, context);
        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token) => Record(context.Message.Text, context);

        public Task<int> HandleAsync(IQueryContext<GetPrice> context, CancellationToken token)
        {
            Steps.Add("query");
            return Task.FromResult(42);
        }

        private Task Record(string text, IMessageContext context)
        {
            Steps.Add(text);
            Deliveries.Add(new Delivery(text, context.MessageId, context.CorrelationId, context.CausationId));
            if (FailOnceOn == text)
            {
                FailOnceOn = null;
                throw new IOException("Delivery failed");
            }
            return Task.CompletedTask;
        }
    }

    public sealed record Open : ICommand;
    public sealed record Close : ICommand;
    public sealed class SagaState { }

    public sealed class OrderSaga : IStartSagaHandler<SagaState, Open>, IEndSagaHandler<SagaState, Close>
    {
        public Task HandleAsync(ISagaContext<SagaState, Open> context, CancellationToken token) =>
            context.PublishAsync(new Notice("saga"), token);

        public Task HandleAsync(ISagaContext<SagaState, Close> context, CancellationToken token) => Task.CompletedTask;
    }
}
