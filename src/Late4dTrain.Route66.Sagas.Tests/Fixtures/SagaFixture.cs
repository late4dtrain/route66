using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class SagaFixture
{
    private const string SagaName = "late4dtrain.checkout";

    private readonly Guid _orderId = Guid.NewGuid();
    private readonly Recorder _recorder = new();
    private ServiceProvider? _serviceProvider;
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

    public void WhenAnOrderIsPlacedFor(decimal total)
    {
        Router.PublishAsync(new OrderPlaced(_orderId, total)).GetAwaiter().GetResult();
    }

    public void WhenAFreeOrderIsPlaced()
    {
        WhenAnOrderIsPlacedFor(0m);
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

    public void WhenPaymentIsReceivedForAnOrderThatWasNeverPlaced()
    {
        AndPaymentIsReceived();
    }

    public void ThenTheStoredStateShouldBe(decimal total, string status)
    {
        var state = StoredState();

        state.Should().NotBeNull();
        state!.Total.Should().Be(total);
        state.Status.Should().Be(status);
    }

    public void ThenTheStepShouldHaveSeenANewSaga()
    {
        _recorder.PlaceOrderSawNewSaga.Should().Equal(true);
    }

    public void ThenThePlaceOrderStepShouldHaveSeenANewSagaThenAnExistingOne()
    {
        _recorder.PlaceOrderSawNewSaga.Should().Equal(true, false);
    }

    public void ThenTheSagaShouldNoLongerBeStored()
    {
        StoredState().Should().BeNull();
    }

    public void ThenOrderConfirmedShouldHaveBeenPublishedOnceTheSagaWasAlreadyDeleted()
    {
        _recorder.OrderConfirmed.Should().ContainSingle().Which.SagaWasStillStored.Should().BeFalse();
    }

    public void ThenOrderConfirmedShouldHaveBeenPublished()
    {
        _recorder.OrderConfirmed.Should().ContainSingle();
    }

    public void ThenOrderConfirmedShouldContinueThePaymentsConversation()
    {
        var confirmed = _recorder.OrderConfirmed.Should().ContainSingle().Subject;

        confirmed.CorrelationId.Should().Be(_paymentCorrelationId);
        confirmed.CausationId.Should().Be(_paymentMessageId);
    }

    public void ThenNoStepShouldHaveRun()
    {
        _recorder.StepsRun.Should().Be(0);
    }

    public void ThenNothingShouldHaveBeenPublished()
    {
        _recorder.OrderConfirmed.Should().BeEmpty();
        _recorder.OrderCancelledCount.Should().Be(0);
    }

    public void ThenTheCancelStepShouldHaveRun(int times)
    {
        _recorder.CancelStepsRun.Should().Be(times);
    }

    public void ThenTheStoredStateShouldKeepBothChanges()
    {
        var state = StoredState();

        state.Should().NotBeNull();
        state!.Status.Should().Be("cancelled");
        state.Note.Should().Be("changed by another message");
    }

    public void ThenOrderCancelledShouldHaveBeenPublishedOnce()
    {
        _recorder.OrderCancelledCount.Should().Be(1);
    }

    private IRouter Router => _serviceProvider!.GetRequiredService<IRouter>();

    private CheckoutState? StoredState()
    {
        var stored = _store!.FindAsync(SagaName, _orderId.ToString()).GetAwaiter().GetResult();

        return stored is null ? null : JsonSerializer.Deserialize<CheckoutState>(stored.State);
    }

    // The saga is registered after the in-process routes on purpose: handler checks run once AddRoute66 has finished.
    private void Build(ISagaStateStore store)
    {
        _store = store;
        var services = new ServiceCollection();
        services.AddSingleton(_recorder);
        services.AddSingleton(store);
        services.AddTransient<IEventHandler<OrderConfirmed>, OrderConfirmedHandler>();
        services.AddTransient<IEventHandler<OrderCancelled>, OrderCancelledHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcess =>
            {
                inProcess.RegisterHandlersFor<OrderPlaced>();
                inProcess.RegisterHandlersFor<PaymentReceived>();
                inProcess.RegisterHandlersFor<CancelOrder>();
                inProcess.RegisterHandlersFor<OrderConfirmed>();
                inProcess.RegisterHandlersFor<OrderCancelled>();
            });

            route66Options.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<CheckoutSaga, CheckoutState>()
                    .Named(SagaName)
                    .StartsWith<OrderPlaced>(message => message.OrderId)
                    .ContinuesWith<PaymentReceived>(message => message.OrderId)
                    .ContinuesWith<CancelOrder>(message => message.OrderId);
            });
        });

        // The test's store replaces the in-memory one UseSagas registered.
        services.AddSingleton(store);
        _serviceProvider = services.BuildServiceProvider();
    }

    public sealed record OrderPlaced(Guid OrderId, decimal Total) : IEvent;

    public sealed record PaymentReceived(Guid OrderId) : IEvent;

    public sealed record CancelOrder(Guid OrderId) : ICommand;

    public sealed record OrderConfirmed(Guid OrderId) : IEvent;

    public sealed record OrderCancelled(Guid OrderId) : IEvent;

    public class CheckoutState
    {
        public decimal Total { get; set; }
        public string? Status { get; set; }
        public string? Note { get; set; }
    }

    public sealed record ConfirmedOrder(bool SagaWasStillStored, string CorrelationId, string? CausationId);

    public sealed class Recorder
    {
        private int _stepsRun;
        private int _cancelStepsRun;
        private int _orderCancelledCount;

        public ConcurrentQueue<bool> PlaceOrderSawNewSaga { get; } = new();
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
        ISagaHandler<CheckoutState, OrderPlaced>,
        ISagaHandler<CheckoutState, PaymentReceived>,
        ISagaHandler<CheckoutState, CancelOrder>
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

            if (context.Message.Total == 0m)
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
            context.Finish();
        }

        public async Task HandleAsync(ISagaContext<CheckoutState, CancelOrder> context, CancellationToken cancellationToken = default)
        {
            _recorder.StepRan();
            _recorder.CancelStepRan();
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
            _recorder.OrderConfirmed.Enqueue(new ConfirmedOrder(stored is not null, context.CorrelationId, context.CausationId));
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
            _recorder.OrderCancelledPublished();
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

        public async Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default)
        {
            if (_race == Race.Insert && Interlocked.Exchange(ref _raced, 1) == 0)
            {
                await _store.InsertAsync(sagaName, sagaKey, state, cancellationToken);
            }

            await _store.InsertAsync(sagaName, sagaKey, state, cancellationToken);
        }

        public async Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
        {
            if (_race == Race.Update && Interlocked.Exchange(ref _raced, 1) == 0)
            {
                var competing = JsonNode.Parse(state)!;
                competing["Status"] = "awaiting payment";
                competing["Note"] = "changed by another message";
                await _store.UpdateAsync(sagaName, sagaKey, competing.ToJsonString(), version, cancellationToken);
            }

            await _store.UpdateAsync(sagaName, sagaKey, state, version, cancellationToken);
        }

        public Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
        {
            return _store.DeleteAsync(sagaName, sagaKey, version, cancellationToken);
        }
    }
}
