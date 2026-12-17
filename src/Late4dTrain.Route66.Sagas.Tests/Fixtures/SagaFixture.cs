using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class SagaFixture
{
    private const string SagaName = "late4dtrain.checkout";

    private readonly Guid _orderId = Guid.NewGuid();
    private readonly Recorder _recorder = new();
    private ServiceProvider? _serviceProvider;
    private MetricCollector<long>? _conflicts;
    private MetricCollector<long>? _skippedMessages;
    private ISagaStateStore? _store;
    private string? _paymentMessageId;
    private string? _paymentCorrelationId;

    public void GivenTheCheckoutSaga()
    {
        Build(new InMemorySagaStateStore());
    }

    public void GivenTheCheckoutSagaWithAStoreWhereAnotherMessageWinsTheFirstSave()
    {
        Build(new RacingSagaStateStore(new InMemorySagaStateStore(), RacingSagaStateStore.Race.Update));
    }

    public void GivenTheCheckoutSagaWithAStoreWhereAnotherMessageStartsItFirst()
    {
        Build(new RacingSagaStateStore(new InMemorySagaStateStore(), RacingSagaStateStore.Race.Insert));
    }

    public void GivenTheCheckoutSagaRememberingOnlyTheLastTwoMessages()
    {
        Build(new InMemorySagaStateStore(), handledMessageIdsToKeep: 2);
    }

    public void GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime()
    {
        _recorder.OrderCancelledFailuresToGo = 1;
        Build(new InMemorySagaStateStore());
    }

    public void WhenAnOrderIsPlacedFor(decimal total)
    {
        Router.PublishAsync(new OrderPlaced(_orderId, total)).GetAwaiter().GetResult();
    }

    public void WhenAFreeOrderIsPlaced()
    {
        WhenAnOrderIsPlacedFor(0m);
    }

    public void WhenAnOrderIsAbandoned()
    {
        Router.PublishAsync(new OrderAbandoned(_orderId)).GetAwaiter().GetResult();
    }

    public void AndThePaymentDeadlinePasses()
    {
        Router.SendAsync(new PaymentDeadlinePassed(_orderId)).GetAwaiter().GetResult();
    }

    public void AndTheOrderIsCancelled()
    {
        Router.SendAsync(new CancelOrder(_orderId)).GetAwaiter().GetResult();
    }

    public void AndPaymentIsReceived()
    {
        Router.PublishAsync(new PaymentReceived(_orderId)).GetAwaiter().GetResult();
        _paymentMessageId = _recorder.PaymentMessageId;
        _paymentCorrelationId = _recorder.PaymentCorrelationId;
    }

    // As a broker delivers a message again: the same message ID both times.
    public void WhenOrderPlacedIsDeliveredTwice()
    {
        var delivery = new MessageMetadata("order-placed-delivery", "conversation", null);
        HandlerRunner.RunEventHandlersAsync(new OrderPlaced(_orderId, 42m), delivery).GetAwaiter().GetResult();
        HandlerRunner.RunEventHandlersAsync(new OrderPlaced(_orderId, 42m), delivery).GetAwaiter().GetResult();
    }

    public async Task WhenTwoProducersEachDeliverTheSameIdTwice()
    {
        var processor = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["order.placed"] = typeof(OrderPlaced) },
            new SystemTextJsonMessageSerializer(), HandlerRunner);
        foreach (var source in new[] { "urn:shop:a", "urn:shop:b", "urn:shop:a", "urn:shop:b" })
        {
            var envelope = new MessageEnvelope("42", source, "order.placed", DateTimeOffset.UtcNow,
                "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new OrderPlaced(_orderId, 42m)));
            (await processor.ProcessAsync(envelope)).IsHandled.ShouldBeTrue();
        }
    }

    public void AndCancelOrderIsDeliveredTwice()
    {
        AndCancelOrderIsDeliveredWithId("cancel-order-delivery");
        AndCancelOrderIsDeliveredWithId("cancel-order-delivery");
    }

    public void AndCancelOrderIsDeliveredWithId(string messageId)
    {
        HandlerRunner.RunCommandHandlerAsync(new CancelOrder(_orderId), new MessageMetadata(messageId, "conversation", null)).GetAwaiter().GetResult();
    }

    public void WhenPaymentIsReceivedForAnOrderThatWasNeverPlaced()
    {
        AndPaymentIsReceived();
    }

    // Looks for every unsent message, however recent; a moment's pause makes sure the step's write is older than now.
    public void AndTheResenderRuns()
    {
        Thread.Sleep(50);
        new SagaUnsentMessageResender(_store!, Router, TimeProvider.System, NullLogger.Instance, TimeSpan.Zero,
            _serviceProvider!.GetRequiredService<SagaSettings>()).ResendAsync().GetAwaiter().GetResult();
    }

    public void ThenTheStoredStateShouldBe(decimal total, string status)
    {
        var state = StoredState();

        state.ShouldNotBeNull();
        state!.Total.ShouldBe(total);
        state.Status.ShouldBe(status);
    }

    public void ThenTheStepShouldHaveSeenANewSaga()
    {
        _recorder.PlaceOrderSawNewSaga.ShouldBe(new[] { true });
    }

    public void ThenThePlaceOrderStepShouldHaveSeenANewSagaThenAnExistingOne()
    {
        _recorder.PlaceOrderSawNewSaga.ShouldBe(new[] { true, false });
    }

    // Nothing at all: not even a finished saga still waiting to send its last messages.
    public void ThenTheSagaShouldNoLongerBeStored()
    {
        _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult().ShouldBeNull();
    }

    // When the event went out, the finished saga (no state) was already stored with the event as its unsent message.
    public void ThenOrderConfirmedShouldHaveGoneOutOnlyOnceStoredWithTheFinishedSaga()
    {
        var confirmed = _recorder.OrderConfirmed.ShouldHaveSingleItem();

        confirmed.StoredState.ShouldBeNull();
        confirmed.StoredUnsentMessages.ShouldNotBeNull().ShouldContain(nameof(OrderConfirmed), Case.Sensitive);
        confirmed.StoredUnsentMessages.ShouldNotBeNull().ShouldContain(confirmed.MessageId, Case.Sensitive);
    }

    public void ThenTheSagaShouldBeCancelledWithOrderCancelledStillUnsent()
    {
        var stored = _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult();

        stored.ShouldNotBeNull();
        JsonSerializer.Deserialize<CheckoutState>(stored!.State!)!.Status.ShouldBe("cancelled");
        stored.UnsentMessages.ShouldNotBeNull().ShouldContain(nameof(OrderCancelled), Case.Sensitive);
        _recorder.OrderCancelledCount.ShouldBe(0);
    }

    public void ThenOrderCancelledShouldHaveGoneOutOnTheRetryUnderItsOriginalMessageId()
    {
        _recorder.OrderCancelledCount.ShouldBe(1);
        _recorder.OrderCancelledAttemptIds.Count().ShouldBe(2);
        _recorder.OrderCancelledAttemptIds.ShouldAllBe(id => id == _recorder.OrderCancelledAttemptIds.First());
    }

    public void ThenOnlyTheFinalCancellationEventShouldRemainPending()
    {
        var stored = _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult();

        stored.ShouldNotBeNull();
        stored!.State.ShouldBeNull();
        stored.UnsentMessages.ShouldNotBeNull().ShouldContain(nameof(OrderCancelled), Case.Sensitive);
        stored.UnsentMessages.ShouldNotBeNull().ShouldContain(_recorder.OrderCancelledAttemptIds.Single(), Case.Sensitive);
        _recorder.OrderCancelledCount.ShouldBe(0);
    }

    public void ThenTheSagaShouldHaveNothingLeftToSend()
    {
        var stored = _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult();

        stored.ShouldNotBeNull();
        stored!.UnsentMessages.ShouldBeNull();
        JsonSerializer.Deserialize<CheckoutState>(stored.State!)!.Status.ShouldBe("cancelled");
    }

    public void ThenTheEventsShouldHaveGoneOutInOrder(params string[] events)
    {
        _recorder.EventsSent.ShouldBe(events);
    }

    public void ThenOrderConfirmedShouldHaveBeenPublished()
    {
        _recorder.OrderConfirmed.ShouldHaveSingleItem();
    }

    public void ThenOrderConfirmedShouldContinueThePaymentsConversation()
    {
        var confirmed = _recorder.OrderConfirmed.ShouldHaveSingleItem();

        confirmed.CorrelationId.ShouldBe(_paymentCorrelationId);
        confirmed.CausationId.ShouldBe(_paymentMessageId);
    }

    public void ThenNoStepShouldHaveRun()
    {
        _recorder.StepsRun.ShouldBe(0);
    }

    public void ThenNothingShouldHaveBeenPublished()
    {
        _recorder.OrderConfirmed.ShouldBeEmpty();
        _recorder.OrderCancelledCount.ShouldBe(0);
    }

    public void ThenTheCancelStepShouldHaveRun(int times)
    {
        _recorder.CancelStepsRun.ShouldBe(times);
    }

    public void ThenTheStoredStateShouldKeepBothChanges()
    {
        var state = StoredState();

        state.ShouldNotBeNull();
        state!.Status.ShouldBe("cancelled");
        state.Note.ShouldBe("changed by another message");
    }

    public void ThenOrderCancelledShouldHaveBeenPublishedOnce()
    {
        _recorder.OrderCancelledCount.ShouldBe(1);
    }

    private IRoute66Router Router => _serviceProvider!.GetRequiredService<IRoute66Router>();

    private HandlerRunner HandlerRunner => _serviceProvider!.GetRequiredService<HandlerRunner>();

    private CheckoutState? StoredState()
    {
        var stored = _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult();

        return stored?.State is null ? null : JsonSerializer.Deserialize<CheckoutState>(stored.State);
    }

    public void ThenTheSagaShouldLogThatItStartedAndFinished()
    {
        SagaLogs().Select(record => (record.Id.Id, record.Id.Name, record.Level))
            .ShouldBe(new (int, string?, LogLevel)[] { (5001, "SagaStarted", LogLevel.Debug), (5002, "SagaFinished", LogLevel.Debug) });
    }

    public void ThenTheSagaShouldLogThatItStartedAndWasCancelled()
    {
        SagaLogs().Select(record => (record.Id.Id, record.Id.Name, record.Level))
            .ShouldBe(new (int, string?, LogLevel)[] { (5001, "SagaStarted", LogLevel.Debug), (5007, "SagaCancelled", LogLevel.Debug) });
    }

    public void ThenTheSecondDeliveryShouldBeLoggedAsAlreadyHandled(string messageId)
    {
        var record = SagaLogs().Where(log => log.Id.Id == 5003).ShouldHaveSingleItem();

        record.Level.ShouldBe(LogLevel.Information);
        record.GetStructuredStateValue("MessageId").ShouldBe(messageId);
    }

    public void ThenTheIgnoredPaymentShouldBeLoggedAsNoSagaRunning()
    {
        var record = SagaLogs().ShouldHaveSingleItem();

        (record.Id.Id, record.Id.Name, record.Level).ShouldBe((5004, "NoSagaRunning", LogLevel.Information));
        record.GetStructuredStateValue("MessageType").ShouldBe(typeof(PaymentReceived).FullName);
    }

    public void ThenOneSkippedMessageShouldBeCounted(string reason)
    {
        var measurement = _skippedMessages!.GetMeasurementSnapshot().ShouldHaveSingleItem();

        measurement.Value.ShouldBe(1);
        measurement.Tags.ShouldContainKeyAndValue("route66.saga.name", SagaName);
        measurement.Tags.ShouldContainKeyAndValue("route66.saga.skip_reason", reason);
    }

    public void ThenOneConflictShouldBeCounted()
    {
        _conflicts!.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("route66.saga.name", SagaName);
    }

    // Saga steps log under Route66's category, naming the saga and its key.
    private IReadOnlyList<FakeLogRecord> SagaLogs()
    {
        var sagaLogs = _serviceProvider!.GetFakeLogCollector().GetSnapshot()
            .Where(record => record.Category == "Late4dTrain.Route66.Sagas.SagaRunner")
            .ToList();
        foreach (var record in sagaLogs)
        {
            record.GetStructuredStateValue("SagaName").ShouldBe(SagaName);
            record.GetStructuredStateValue("SagaKey").ShouldBe(_orderId.ToString());
        }

        return sagaLogs;
    }

    // The saga is registered after the Direct routes on purpose: handler checks run once AddRoute66 has finished.
    private void Build(ISagaStateStore store, int handledMessageIdsToKeep = 100)
    {
        _store = store;
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddFakeLogging());
        services.AddMetrics();
        services.AddSingleton(_recorder);
        services.AddSingleton(store);
        services.AddTransient<IEventHandler<OrderConfirmed>, OrderConfirmedHandler>();
        services.AddTransient<IEventHandler<OrderCancelled>, OrderCancelledHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(direct =>
            {
                direct.Publish<OrderPlaced>();
                direct.Publish<PaymentReceived>();
                direct.Send<CancelOrder>();
                direct.Send<PaymentDeadlinePassed>();
                direct.Publish<OrderConfirmed>();
                direct.Publish<OrderCancelled>();
                direct.Publish<OrderAbandoned>();
            });

            route66Options.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.HandledMessageIdsToKeep = handledMessageIdsToKeep;
                sagas.Add<CheckoutSaga, CheckoutState>()
                    .Named(SagaName)
                    .StartsWith<OrderPlaced>(message => message.OrderId)
                    .EndsWith<PaymentReceived>(message => message.OrderId)
                    .ContinuesWith<CancelOrder>(message => message.OrderId)
                    .ContinuesWith<PaymentDeadlinePassed>(message => message.OrderId)
                    .CancelsWith<OrderAbandoned>(message => message.OrderId);
            });
        });

        // The test's store replaces the in-memory one UseSagas registered.
        services.AddSingleton(store);
        _serviceProvider = services.BuildServiceProvider();
        var meterFactory = _serviceProvider.GetRequiredService<IMeterFactory>();
        _conflicts = new MetricCollector<long>(meterFactory, Route66Telemetry.MeterName, "route66.saga.conflicts");
        _skippedMessages = new MetricCollector<long>(meterFactory, Route66Telemetry.MeterName, "route66.saga.skipped_messages");
    }

    public sealed record OrderPlaced(Guid OrderId, decimal Total) : IEvent;

    public sealed record PaymentReceived(Guid OrderId) : IEvent;

    public sealed record CancelOrder(Guid OrderId) : ICommand;

    public sealed record PaymentDeadlinePassed(Guid OrderId) : ICommand;

    public sealed record OrderAbandoned(Guid OrderId) : IEvent;

    public sealed record OrderConfirmed(Guid OrderId) : IEvent;

    public sealed record OrderCancelled(Guid OrderId) : IEvent;

    public class CheckoutState
    {
        public decimal Total { get; set; }
        public string? Status { get; set; }
        public string? Note { get; set; }
    }

    public sealed record ConfirmedOrder(string? StoredState, string? StoredUnsentMessages, string MessageId, string CorrelationId, string? CausationId);

    public sealed class Recorder
    {
        private int _stepsRun;
        private int _cancelStepsRun;
        private int _orderCancelledCount;

        public ConcurrentQueue<bool> PlaceOrderSawNewSaga { get; } = new();
        public ConcurrentQueue<string> EventsSent { get; } = new();
        public ConcurrentQueue<string> OrderCancelledAttemptIds { get; } = new();
        public int OrderCancelledFailuresToGo { get; set; }
        public ConcurrentQueue<ConfirmedOrder> OrderConfirmed { get; } = new();
        public string? PaymentMessageId { get; set; }
        public string? PaymentCorrelationId { get; set; }
        public int StepsRun => _stepsRun;
        public int CancelStepsRun => _cancelStepsRun;
        public int OrderCancelledCount => _orderCancelledCount;

        public void StepRan() => Interlocked.Increment(ref _stepsRun);
        public void CancelStepRan() => Interlocked.Increment(ref _cancelStepsRun);
        public void OrderCancelledPublished() => Interlocked.Increment(ref _orderCancelledCount);
    }

    public sealed class CheckoutSaga :
        IStartSagaHandler<CheckoutState, OrderPlaced>,
        IEndSagaHandler<CheckoutState, PaymentReceived>,
        IContinueSagaHandler<CheckoutState, CancelOrder>,
        IContinueSagaHandler<CheckoutState, PaymentDeadlinePassed>,
        ICancelSagaHandler<CheckoutState, OrderAbandoned>
    {
        private readonly Recorder _recorder;

        public CheckoutSaga(Recorder recorder)
        {
            _recorder = recorder;
        }

        public async Task HandleAsync(ISagaContext<CheckoutState, OrderPlaced> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            _recorder.PlaceOrderSawNewSaga.Enqueue(context.IsNew);
            context.State.Total = context.Message.Total;
            context.State.Status = "awaiting payment";

            if (context.Message.Total < 0m)
            {
                context.Cancel();
            }
            else if (context.Message.Total == 0m)
            {
                await context.PublishAsync(new OrderConfirmed(context.Message.OrderId), cancellationToken);
                context.Finish();
            }
        }

        public async Task HandleAsync(ISagaContext<CheckoutState, PaymentReceived> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            _recorder.PaymentMessageId = context.MessageId;
            _recorder.PaymentCorrelationId = context.CorrelationId;
            context.State.Status = "paid";

            await context.PublishAsync(new OrderConfirmed(context.Message.OrderId), cancellationToken);
        }

        public async Task HandleAsync(ISagaContext<CheckoutState, CancelOrder> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            _recorder.CancelStepRan();
            context.State.Status = "cancelled";

            await context.PublishAsync(new OrderCancelled(context.Message.OrderId), cancellationToken);
        }

        public Task HandleAsync(ISagaContext<CheckoutState, PaymentDeadlinePassed> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            if (context.State.Status == "awaiting payment")
            {
                context.Cancel();
            }

            return Task.CompletedTask;
        }

        public async Task HandleAsync(ISagaContext<CheckoutState, OrderAbandoned> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            context.State.Status = "cancelled";

            await context.PublishAsync(new OrderCancelled(context.Message.OrderId), cancellationToken);
        }
    }

    // Checks the store when the event arrives, to show the saga's change was saved before the event went out.
    public sealed class OrderConfirmedHandler : IEventHandler<OrderConfirmed>
    {
        private readonly Recorder _recorder;
        private readonly ISagaStateStore _store;

        public OrderConfirmedHandler(Recorder recorder, ISagaStateStore store)
        {
            _recorder = recorder;
            _store = store;
        }

        public async Task HandleAsync(IMessageContext<OrderConfirmed> context, CancellationToken cancellationToken = default)
        {
            var stored = await _store.FindAsync(SagaName, context.Message.OrderId.ToString(), cancellationToken);
            _recorder.OrderConfirmed.Enqueue(new ConfirmedOrder(stored?.State, stored?.UnsentMessages, context.MessageId, context.CorrelationId, context.CausationId));
            _recorder.EventsSent.Enqueue(nameof(OrderConfirmed));
        }
    }

    public sealed class OrderCancelledHandler : IEventHandler<OrderCancelled>
    {
        private readonly Recorder _recorder;

        public OrderCancelledHandler(Recorder recorder)
        {
            _recorder = recorder;
        }

        public Task HandleAsync(IMessageContext<OrderCancelled> context, CancellationToken cancellationToken = default)
        {
            _recorder.OrderCancelledAttemptIds.Enqueue(context.MessageId);
            if (_recorder.OrderCancelledFailuresToGo > 0)
            {
                _recorder.OrderCancelledFailuresToGo--;
                throw new InvalidOperationException("The notification service is down.");
            }

            _recorder.OrderCancelledPublished();
            _recorder.EventsSent.Enqueue(nameof(OrderCancelled));
            return Task.CompletedTask;
        }
    }

    // Lets another message win the first save: before the saga's first update (or insert), it makes a competing change.
    public sealed class RacingSagaStateStore : ISagaStateStore
    {
        public enum Race
        {
            Update,
            Insert
        }

        private readonly ISagaStateStore _store;
        private readonly Race _race;
        private int _raced;

        public RacingSagaStateStore(ISagaStateStore store, Race race)
        {
            _store = store;
            _race = race;
        }

        public Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
        {
            return _store.FindAsync(sagaName, sagaKey, cancellationToken);
        }

        public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
        {
            if (_race == Race.Insert && Interlocked.Exchange(ref _raced, 1) == 0)
            {
                await _store.InsertAsync(sagaName, sagaKey, new SagaRecord(record.State, null, AnotherMessageHandled(null)), cancellationToken);
            }

            return await _store.InsertAsync(sagaName, sagaKey, record, cancellationToken);
        }

        public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
        {
            if (_race == Race.Update && record.State is not null && Interlocked.Exchange(ref _raced, 1) == 0)
            {
                var current = await _store.FindAsync(sagaName, sagaKey, cancellationToken);
                var competing = JsonNode.Parse(record.State)!;
                competing["Status"] = "awaiting payment";
                competing["Note"] = "changed by another message";
                await _store.UpdateAsync(sagaName, sagaKey, new SagaRecord(competing.ToJsonString(), null, AnotherMessageHandled(current?.HandledMessageIds)), version, cancellationToken);
            }

            return await _store.UpdateAsync(sagaName, sagaKey, record, version, cancellationToken);
        }

        // The competing write comes from a different message, so it records that message's ID, not the one being handled.
        private static string AnotherMessageHandled(string? handledMessageIds)
        {
            var history = handledMessageIds is null ? new JsonArray() : JsonNode.Parse(handledMessageIds)!;
            var ids = history as JsonArray ?? history["MessageIds"]!.AsArray();
            ids.Add("another-message");
            return history.ToJsonString();
        }

        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default)
        {
            return _store.FindWithUnsentMessagesAsync(changedBefore, maxCount, cancellationToken);
        }

        public Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
        {
            return _store.DeleteAsync(sagaName, sagaKey, version, cancellationToken);
        }
    }
}
