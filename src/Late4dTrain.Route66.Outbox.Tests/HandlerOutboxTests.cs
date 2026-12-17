using System.Text.Json;
using AutoFixture.Xunit2;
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
using Shouldly;
using TestStack.BDDfy;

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
        await using var services = Build(_clock, _recorder, async (context, router) =>
        {
            await context.SendAsync(new Reserve("stock"));
            await router.PublishAsync(new Notice("placed"));
            throw new IOException("Handler failed");
        }, capture);

        await Assert.ThrowsAsync<IOException>(() => PlaceAsync(services));

        _recorder.Steps.ShouldBe(new[] { "begin 1", "stock", "placed" });
    }

    [Theory]
    [InlineData(Capture.Orders)]
    [InlineData(Capture.All)]
    public async Task ContextAndInjectedRouter_SnapshotMessagesAndFlushInOrderAfterTheHandlerReturns(Capture capture)
    {
        await using var services = Build(_clock, _recorder, async (context, router) =>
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

        _recorder.Steps.ShouldBe(new[] { "begin 1", "query", "end 1", "placed", "stock", "price 42", "shipping" });
        _recorder.Deliveries.Select(delivery => delivery.Id).ShouldBeUnique();
        foreach (var delivery in _recorder.Deliveries)
        {
            delivery.Id.ShouldNotBeNullOrEmpty();
            delivery.Id.ShouldNotBe("order-1");
            delivery.Correlation.ShouldBe("conversation");
            delivery.Cause.ShouldBe("order-1");
        }
        (await DrainAsync(services)).ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task AfterCommit_TheContextPreservesCorrelationButCannotReopenTheBatch(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACompletedOrderWithADeferredPublish())
                .When(_ => fixture.WhenThePublishResumesInTheHandlersExecutionContext())
                .Then(_ => fixture.ThenTheClosedOutboxRejectsThePublish())
                .And(_ => fixture.ThenAnIndependentPublishKeepsTheConversationButHasNoOutboxRetry())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task HandlerRetry_DiscardsTheFirstAttemptAndCommitsOnlyTheSuccessfulAttempt(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAHandlerThatFailsOnItsFirstAttempt())
                .When(_ => fixture.WhenTheSameOrderArrivesTwice())
                .Then(_ => fixture.ThenOnlyTheSuccessfulAttemptIsDispatched())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailedSend_RetriesAtTheFailedMessageWithItsOriginalIdentityAndNeverReplaysThePrefix(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailurePublishingTheReceipt())
                .When(_ => fixture.WhenTheFailedSendIsRetried())
                .Then(_ => fixture.ThenOnlyTheRemainingMessagesAreDeliveredWithTheirOriginalIds())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ACompletedReceipt_SkipsOnlyTheSameIncomingIdEvenWhenThereWasNothingToSend(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenACompletedOrderWithNoOutgoingMessages())
                .When(_ => fixture.WhenTheSameOrderAndADifferentOrderArrive())
                .Then(_ => fixture.ThenOnlyTheNewOrderIsHandled())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailedEventSubscriber_RollsBackTheEntireFanOutAndAllowsRedelivery(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAReviewSubscriberThatFailsOnce())
                .When(_ => fixture.WhenTheReviewIsRedeliveredAfterRollback())
                .Then(_ => fixture.ThenAllSubscribersRunAgainButPublishOnlyOnce())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task CancellationBeforeCommit_DropsTheBatchAndDoesNotConsumeTheReceipt(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenCancellationBeforeCommit())
                .When(_ => fixture.WhenTheCancelledOrderIsRedelivered())
                .Then(_ => fixture.ThenTheOrderCanStillBeCommitted())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task MissingOutgoingRoute_RejectsTheAttemptBeforeAnyEarlierMessageEscapes(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAMessageWithNoRouteAfterAValidNotice())
                .When(_ => fixture.WhenTheOrderFails())
                .Then(_ => fixture.ThenTheMissingRouteIsReportedWithoutSendingTheNotice())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ADirectChildCommand_UsesItsOwnBatchAndCausationAfterTheParentReturns(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOrderThatPlacesAChildOrder())
                .When(_ => fixture.WhenTheParentIsHandled())
                .Then(_ => fixture.ThenTheChildHasItsOwnBatchAndCausation())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task BrokerReceipts_IncludeTheProducerAndIgnorePoisonInputBeforeDispatch(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenABrokerOrderHandler())
                .When(_ => fixture.WhenTwoProducersReuseAnIdAfterAMalformedMessage())
                .Then(_ => fixture.ThenThereIsOneDeliveryPerProducer())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AFailedSagaEvent_RemainsInTheSagaStoreUntilTheNextSagaStep(DispatchFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenASagaWithAFailedEvent())
                .When(_ => fixture.WhenTheOrdinaryOutboxDrainsBeforeTheSagaCloses())
                .Then(_ => fixture.ThenTheSagaDeliversTheOriginalEventAndIsDeleted())
                .BDDfy();
        }
    }

    public sealed class DispatchFixture : IAsyncDisposable
    {
        private readonly ManualClock _clock = new();
        private readonly Recorder _recorder = new();
        private readonly CancellationTokenSource _cancellation = new();
        private ServiceProvider _services = null!;
        private Delivery _failed = null!;
        private Exception? _error;
        private ExecutionContext _handlerFlow = null!;
        private Func<Task> _publish = null!;

        public async Task GivenACompletedOrderWithADeferredPublish()
        {
            _services = Build(_clock, _recorder, (context, _) =>
            {
                _handlerFlow = ExecutionContext.Capture()!;
                _publish = () => context.PublishAsync(new Notice("follow-up"));
                return Task.CompletedTask;
            });
            await PlaceAsync(_services);
        }

        public async Task WhenThePublishResumesInTheHandlersExecutionContext()
        {
            // Resume a child after commit without racing the handler or relying on a timer.
            Task<Exception?> result = null!;
            ExecutionContext.Run(_handlerFlow, _ => result = Record.ExceptionAsync(_publish), null);
            _error = await result;
        }

        public void ThenTheClosedOutboxRejectsThePublish()
        {
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("closed");
            _recorder.Deliveries.ShouldBeEmpty();
        }

        public async Task ThenAnIndependentPublishKeepsTheConversationButHasNoOutboxRetry()
        {
            _recorder.FailOnceOn = "follow-up";
            (await Record.ExceptionAsync(_publish)).ShouldBeOfType<IOException>();
            var delivery = _recorder.Deliveries.ShouldHaveSingleItem();
            delivery.Correlation.ShouldBe("conversation");
            delivery.Cause.ShouldBe("order-1");
            _clock.Advance();
            (await DrainAsync(_services)).ShouldBe(0);
        }

        public void GivenAHandlerThatFailsOnItsFirstAttempt()
        {
            _services = Build(_clock, _recorder, async (context, router) =>
            {
                var number = _recorder.Handlers.Count;
                await context.SendAsync(new Reserve($"stock {number}"));
                await router.PublishAsync(new Notice($"placed {number}"));
                if (number == 1)
                {
                    throw new IOException("Retry this attempt");
                }
            }, retry: true);
        }

        public async Task WhenTheSameOrderArrivesTwice()
        {
            await PlaceAsync(_services);
            await PlaceAsync(_services);
        }

        public async Task ThenOnlyTheSuccessfulAttemptIsDispatched()
        {
            _recorder.Handlers.Count.ShouldBe(2);
            _recorder.Handlers.ShouldBeUnique();
            _recorder.Steps.ShouldBe(new[] { "begin 1", "begin 1", "end 1", "stock 2", "placed 2" });
            (await DrainAsync(_services)).ShouldBe(0);
        }

        public async Task GivenAFailurePublishingTheReceipt()
        {
            _recorder.FailOnceOn = "receipt";
            _services = Build(_clock, _recorder, async (context, router) =>
            {
                await context.SendAsync(new Reserve("stock"));
                await router.PublishAsync(new Notice("receipt"));
                await context.SendAsync(new Reserve("shipping"));
            });

            await PlaceAsync(_services);
        }

        public async Task WhenTheFailedSendIsRetried()
        {
            _recorder.Steps.ShouldBe(new[] { "begin 1", "end 1", "stock", "receipt" });
            _failed = _recorder.Deliveries[1];
            _clock.Advance();
            await DrainAsync(_services);
        }

        public async Task ThenOnlyTheRemainingMessagesAreDeliveredWithTheirOriginalIds()
        {
            _recorder.Steps.ShouldBe(new[] { "begin 1", "end 1", "stock", "receipt", "receipt", "shipping" });
            _recorder.Deliveries[2].ShouldBe(_failed);
            _failed.Correlation.ShouldBe("conversation");
            _failed.Cause.ShouldBe("order-1");
            await PlaceAsync(_services);
            _recorder.Handlers.ShouldHaveSingleItem();
            _recorder.Deliveries.Count.ShouldBe(4);
            (await DrainAsync(_services)).ShouldBe(0);
        }

        public async Task GivenACompletedOrderWithNoOutgoingMessages()
        {
            _services = Build(_clock, _recorder);

            await PlaceAsync(_services);
        }

        public async Task WhenTheSameOrderAndADifferentOrderArrive()
        {
            await PlaceAsync(_services);
            await PlaceAsync(_services, id: "order-2");
        }

        public void ThenOnlyTheNewOrderIsHandled()
        {
            _recorder.Handlers.Count.ShouldBe(2);
            _recorder.Deliveries.ShouldBeEmpty();
        }

        public void GivenAReviewSubscriberThatFailsOnce()
        {
            _services = Build(_clock, _recorder, capture: Capture.Reviews);
        }

        public async Task WhenTheReviewIsRedeliveredAfterRollback()
        {
            var router = _services.GetRequiredService<IEventRouter>();
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("review-1", "conversation", null));

            (await Record.ExceptionAsync(() => router.PublishAsync(new Review()))).ShouldBeOfType<IOException>();
            _recorder.Deliveries.ShouldBeEmpty();
            await router.PublishAsync(new Review());
            await router.PublishAsync(new Review());
        }

        public void ThenAllSubscribersRunAgainButPublishOnlyOnce()
        {
            _recorder.Steps.ShouldBe(new[] { "review", "approve", "review", "approve", "stock", "approved" });
        }

        public void GivenCancellationBeforeCommit()
        {
            _services = Build(_clock, _recorder, async (context, _) =>
            {
                await context.PublishAsync(new Notice("placed"));
                if (_recorder.Handlers.Count == 1)
                {
                    _cancellation.Cancel();
                    _cancellation.Token.ThrowIfCancellationRequested();
                }
            });
        }

        public async Task WhenTheCancelledOrderIsRedelivered()
        {
            (await Record.ExceptionAsync(() => PlaceAsync(_services, token: _cancellation.Token))).ShouldBeAssignableTo<OperationCanceledException>();
            _clock.Advance();
            (await DrainAsync(_services)).ShouldBe(0);
            _recorder.Deliveries.ShouldBeEmpty();

            await PlaceAsync(_services);
        }

        public void ThenTheOrderCanStillBeCommitted()
        {
            _recorder.Steps.ShouldBe(new[] { "begin 1", "begin 1", "end 1", "placed" });
        }

        public void GivenAMessageWithNoRouteAfterAValidNotice()
        {
            _services = Build(_clock, _recorder, async (context, router) =>
            {
                await context.PublishAsync(new Notice("placed"));
                await router.SendAsync(new Unrouted());
            });
        }

        public async Task WhenTheOrderFails()
        {
            _error = await Record.ExceptionAsync(() => PlaceAsync(_services));
        }

        public async Task ThenTheMissingRouteIsReportedWithoutSendingTheNotice()
        {
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(nameof(Unrouted), Case.Sensitive);
            _clock.Advance();
            (await DrainAsync(_services)).ShouldBe(0);
            _recorder.Deliveries.ShouldBeEmpty();
        }

        public void GivenAnOrderThatPlacesAChildOrder()
        {
            _services = Build(_clock, _recorder, async (context, _) =>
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
        }

        public async Task WhenTheParentIsHandled()
        {
            await PlaceAsync(_services);
        }

        public async Task ThenTheChildHasItsOwnBatchAndCausation()
        {
            _recorder.Steps.ShouldBe(new[] { "begin 1", "end 1", "begin 2", "end 2", "child" });
            var child = _recorder.Handlers[1];
            child.MessageId.ShouldNotBe("order-1");
            child.Cause.ShouldBe("order-1");
            _recorder.Deliveries.Single().Cause.ShouldBe(child.MessageId);
            _recorder.Deliveries.Single().Correlation.ShouldBe("conversation");
            (await DrainAsync(_services)).ShouldBe(0);
        }

        public void GivenABrokerOrderHandler()
        {
            _services = Build(_clock, _recorder, (context, _) => context.PublishAsync(new Notice("placed")));
        }

        public async Task WhenTwoProducersReuseAnIdAfterAMalformedMessage()
        {
            var processor = new ReceivedMessageProcessor(
                new Dictionary<string, Type> { ["place"] = typeof(PlaceOrder) },
                new SystemTextJsonMessageSerializer(), _services.GetRequiredService<HandlerRunner>());

            Task<ReceiveResult> DeliverAsync(string source, byte[] data) => processor.ProcessAsync(
                new MessageEnvelope("42", source, "place", DateTimeOffset.UtcNow, "application/json", "conversation", null, data));

            (await DeliverAsync("urn:shop:a", "{"u8.ToArray())).IsHandled.ShouldBeFalse();
            _recorder.Handlers.ShouldBeEmpty();
            var body = JsonSerializer.SerializeToUtf8Bytes(new PlaceOrder(1));
            foreach (var source in new[] { "urn:shop:a", "urn:shop:a", "urn:shop:b", "urn:shop:b" })
            {
                (await DeliverAsync(source, body)).IsHandled.ShouldBeTrue();
            }
        }

        public void ThenThereIsOneDeliveryPerProducer()
        {
            _recorder.Handlers.Count.ShouldBe(2);
            _recorder.Deliveries.Count.ShouldBe(2);
            _recorder.Deliveries.ShouldAllBe(delivery => delivery.Cause == "42");
        }

        public async Task GivenASagaWithAFailedEvent()
        {
            _recorder.FailOnceOn = "saga";
            _services = Build(_clock, _recorder, capture: Capture.All, saga: true);
            var router = _services.GetRequiredService<ICommandRouter>();
            await router.SendAsync(new Open());
        }

        public async Task WhenTheOrdinaryOutboxDrainsBeforeTheSagaCloses()
        {
            var pending = await _services.GetRequiredService<ISagaStateStore>().FindAsync("orders", "one");
            pending!.UnsentMessages!.ShouldContain(_recorder.Deliveries.Single().Id, Case.Sensitive);
            _clock.Advance();
            (await DrainAsync(_services)).ShouldBe(0);
            _recorder.Deliveries.ShouldHaveSingleItem();

            await _services.GetRequiredService<ICommandRouter>().SendAsync(new Close());
        }

        public async Task ThenTheSagaDeliversTheOriginalEventAndIsDeleted()
        {
            _recorder.Deliveries.Count.ShouldBe(2);
            _recorder.Deliveries[1].ShouldBe(_recorder.Deliveries[0]);
            (await _services.GetRequiredService<ISagaStateStore>().FindAsync("orders", "one")).ShouldBeNull();
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Dispose();
            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
    }

    private static async Task PlaceAsync(ServiceProvider services, string id = "order-1", CancellationToken token = default)
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", "parent"));
        await services.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(1), token);
    }

    private static Task<int> DrainAsync(ServiceProvider services) =>
        services.GetRequiredService<OutboxDispatcher>().DrainAsync();

    public enum Capture { None, Orders, Reviews, All }

    private static ServiceProvider Build(ManualClock clock, Recorder recorder,
        Func<IMessageContext<PlaceOrder>, IRoute66Router, Task>? handle = null,
        Capture capture = Capture.Orders, bool retry = false, bool saga = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(recorder);
        services.AddScoped<ICommandHandler<PlaceOrder>>(provider =>
            new PlaceHandler(recorder, provider.GetRequiredService<IRoute66Router>(), handle));
        services.AddSingleton<ICommandHandler<Reserve>>(recorder);
        services.AddSingleton<IEventHandler<Notice>>(recorder);
        services.AddSingleton<IQueryHandler<GetPrice, int>>(recorder);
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
