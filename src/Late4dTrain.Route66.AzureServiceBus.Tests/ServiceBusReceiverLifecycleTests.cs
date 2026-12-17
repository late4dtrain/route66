using System.Diagnostics;
using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public sealed class ServiceBusReceiverLifecycleTests
{
    [Theory]
    [InlineAutoData("complete", "handled", false)]
    [InlineAutoData("abandon", "failed", false)]
    [InlineAutoData("dead_letter", "rejected", false)]
    [InlineAutoData("complete", "handled", true)]
    public async Task SettlementFailurePreservesTheProcessingOutcome(string operation, string result, bool cancel, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAReceiverThatCannotSettle(operation, cancel))
            .When(_ => fixture.WhenReceivingAsync())
            .Then(_ => fixture.ThenTheOriginalSettlementFailureShouldEscape(cancel))
            .And(_ => fixture.AndTheOnlyObservationShouldDescribeBothOutcomes(operation, result, cancel))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task InvalidHandlerPausesTheProcessorUntilExplicitRestart(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenABrokenFactory())
            .When(_ => fixture.WhenReceivingAsync())
            .Then(_ => fixture.ThenTheProcessorShouldPauseAsync())
            .And(_ => fixture.AndAnAutomaticProcessorCannotCompleteALateDeliveryAsync())
            .And(_ => fixture.AndTheRepairedFactoryShouldProcessRedeliveryAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task HealthTracksProcessorLifecycleIndependentlyOfTransientErrors(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenARunningProcessorAsync())
            .When(_ => fixture.WhenTheProcessorReportsAnErrorAsync())
            .Then(_ => fixture.ThenTheReceiverShouldRemainActive())
            .And(_ => fixture.AndDeliberatePausesShouldYieldToStopAsync())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task StoppedOrUncertainProcessorCannotDispatchALateDelivery(bool cancelledPause, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenARunningProcessorAsync())
            .When(_ => fixture.WhenIntakeClosesAsync(cancelledPause))
            .Then(_ => fixture.ThenLateDeliveriesShouldRemainUnsettledAsync())
            .And(_ => fixture.AndRestartRequiresRetirementAsync(cancelledPause))
            .BDDfy();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Processor _processor = new();
        private readonly Receiver _receiver = new();
        private readonly ServiceProvider _provider;
        private readonly ServiceBusReceiveLoop _loop;
        private readonly MetricCollector<long> _settlements;
        private readonly Guid _id;
        private bool _broken;
        private bool _reject;
        private bool _fail;
        private Exception? _error;
        private ActivityTraceId _trace;
        private ReceiverSnapshot? _active;
        private int _calls;
        private int _activations;

        public Scenario(Guid id)
        {
            _id = id;
            var services = new ServiceCollection();
            services.AddScoped<IEventHandler<Notice>>(_ =>
            {
                _activations++;
                return _broken ? null! : new NoticeHandler(this);
            });
            services.AddRoute66(_ => { });
            _provider = services.BuildServiceProvider();
            var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
                new SystemTextJsonMessageSerializer(), _provider.GetRequiredService<HandlerRunner>(), null, null, null, null, [typeof(Notice)]);
            var metrics = _provider.GetRequiredService<Route66Metrics>();
            _settlements = new MetricCollector<long>(metrics.Meter, "route66.settlements");
            _loop = new ServiceBusReceiveLoop(_processor, messages, NullLogger.Instance, metrics);
        }

        private sealed class NoticeHandler(Scenario scenario) : IEventHandler<Notice>
        {
            public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
            {
                scenario._calls++;
                return scenario._fail ? Task.FromException(new IOException()) : Task.CompletedTask;
            }
        }

        public void GivenAReceiverThatCannotSettle(string operation, bool cancel)
        {
            _fail = operation == "abandon";
            _reject = operation == "dead_letter";
            _receiver.Failure = cancel ? new OperationCanceledException() :
                new ServiceBusException("Lost lock", ServiceBusFailureReason.MessageLockLost);
        }

        public void GivenABrokenFactory()
        {
            _broken = true;
            _receiver.BeforeAbandonReturns = async message =>
            {
                _receiver.BeforeAbandonReturns = null;
                _loop.Snapshot.Cause.ShouldBe(ReceiverCause.InvalidHandler);
                await _processor.DeliverAsync(new ProcessMessageEventArgs(message, _receiver, default));
                _processor.Stopped.Task.IsCompleted.ShouldBeFalse();
            };
        }

        public async Task GivenARunningProcessorAsync()
        {
            _loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
            await _loop.StartAsync();
            _active = _loop.Snapshot;
        }

        public async Task WhenReceivingAsync()
        {
            await _loop.StartAsync();
            using var trace = RecordedSpans.BeginTrace();
            _trace = trace.TraceId;
            var properties = new Dictionary<string, object> { ["cloudEvents_type"] = _reject ? "other" : "notice" };
            var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"),
                messageId: _id.ToString(), properties: properties);
            _error = await Record.ExceptionAsync(() => _processor.DeliverAsync(new ProcessMessageEventArgs(message, _receiver, default)));
        }

        public void ThenTheOriginalSettlementFailureShouldEscape(bool cancel)
        {
            _error.ShouldBeSameAs(_receiver.Failure);
            _error!.GetType().ShouldBe(cancel ? typeof(OperationCanceledException) : typeof(ServiceBusException));
            _calls.ShouldBe(_reject ? 0 : 1);
        }

        public void AndTheOnlyObservationShouldDescribeBothOutcomes(string operation, string result, bool cancel)
        {
            _receiver.Operations.ShouldHaveSingleItem().ShouldBe(operation);
            var tags = _settlements.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags;
            tags.ShouldContainKeyAndValue("route66.processing.result", result);
            tags.ShouldContainKeyAndValue("route66.settlement.operation", operation);
            tags.ShouldContainKeyAndValue("route66.settlement.outcome", cancel ? "cancelled" : "failed");
            tags.ShouldContainKeyAndValue("route66.endpoint", _processor.EntityPath);
            var span = RecordedSpans.In(_trace).Single(span => span.Kind == ActivityKind.Consumer);
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.GetTagItem("route66.processing.result").ShouldBe(result);
            span.GetTagItem("error.type").ShouldBe(_error!.GetType().FullName);
        }

        public async Task ThenTheProcessorShouldPauseAsync()
        {
            _error.ShouldBeNull();
            await _processor.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
            _loop.Snapshot.Cause.ShouldBe(ReceiverCause.InvalidHandler);
            _receiver.Operations.ShouldHaveSingleItem().ShouldBe("abandon");
            _activations.ShouldBe(1);
            _calls.ShouldBe(0);
        }

        public async Task AndTheRepairedFactoryShouldProcessRedeliveryAsync()
        {
            _broken = false;
            await WhenReceivingAsync();
            _error.ShouldBeNull();
            _calls.ShouldBe(1);
            _loop.Snapshot.State.ShouldBe(ReceiverState.Active);
            _receiver.Operations.ShouldBe(new[] { "abandon", "complete" });
        }

        public async Task AndAnAutomaticProcessorCannotCompleteALateDeliveryAsync()
        {
            _processor.Automatic = true;
            var late = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"));
            var failure = await Record.ExceptionAsync(() => _processor.DeliverAsync(new ProcessMessageEventArgs(late, _receiver, default)));
            failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("AutoCompleteMessages");
            _receiver.Operations.ShouldHaveSingleItem();
            _processor.Automatic = false;
        }

        public async Task WhenIntakeClosesAsync(bool cancelledPause)
        {
            if (!cancelledPause)
            {
                await _loop.StopAsync();
                return;
            }

            using var deadline = new CancellationTokenSource();
            _processor.Drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pause = _loop.PauseAsync(deadline.Token);
            deadline.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause);
            _loop.Snapshot.Cause.ShouldBe(ReceiverCause.RetirementFailed);
            _processor.IsProcessing.ShouldBeTrue();
            _processor.Drain.SetResult();
        }

        public async Task ThenLateDeliveriesShouldRemainUnsettledAsync()
        {
            var properties = new Dictionary<string, object> { ["cloudEvents_type"] = "notice" };
            var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"),
                messageId: _id.ToString(), properties: properties);
            await _processor.DeliverAsync(new ProcessMessageEventArgs(message, _receiver, default));
            _receiver.Operations.ShouldBeEmpty();
            _activations.ShouldBe(0);
        }

        public async Task AndRestartRequiresRetirementAsync(bool cancelledPause)
        {
            if (cancelledPause)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => _loop.StartAsync());
                await _loop.StopAsync();
            }
            await WhenReceivingAsync();
            _error.ShouldBeNull();
            _receiver.Operations.ShouldHaveSingleItem().ShouldBe("complete");
        }

        public Task WhenTheProcessorReportsAnErrorAsync() => _processor.ReportErrorAsync();

        public void ThenTheReceiverShouldRemainActive()
        {
            _loop.Snapshot.ShouldBeSameAs(_active);
            _loop.Snapshot.State.ShouldBe(ReceiverState.Active);
        }

        public async Task AndDeliberatePausesShouldYieldToStopAsync()
        {
            _processor.Drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var pause = _loop.PauseAsync();
                _loop.Snapshot.Cause.ShouldBe(ReceiverCause.Pressure);
                var stop = _loop.StopAsync();
                await _loop.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
                _loop.Snapshot.State.ShouldBe(ReceiverState.Stopping);
                _processor.Drain.SetResult();
                await Task.WhenAll(pause, stop).WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                _processor.Drain.TrySetResult();
            }
            _loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
            await _loop.StartAsync();
            _loop.Snapshot.State.ShouldBe(ReceiverState.Active);
        }

        public async ValueTask DisposeAsync()
        {
            _settlements.Dispose();
            await _loop.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private sealed record Notice : IEvent;

    private sealed class Processor : ServiceBusProcessor
    {
        private bool _active;
        public bool Automatic { get; set; }
        public override bool AutoCompleteMessages => Automatic;
        public override string EntityPath => "orders/Subscriptions/board";
        public override bool IsProcessing => _active;
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Drain { get; set; }

        public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
        {
            _active = true;
            return Task.CompletedTask;
        }

        public override async Task StopProcessingAsync(CancellationToken cancellationToken = default)
        {
            if (Drain is not null)
            {
                await Drain.Task.WaitAsync(cancellationToken);
            }
            _active = false;
            Stopped.TrySetResult();
        }

        public Task DeliverAsync(ProcessMessageEventArgs args) => OnProcessMessageAsync(args);

        public Task ReportErrorAsync() => OnProcessErrorAsync(new ProcessErrorEventArgs(new IOException(),
            ServiceBusErrorSource.Receive, "local", EntityPath, "test", default));

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Receiver : ServiceBusReceiver
    {
        public List<string> Operations { get; } = new();
        public Exception? Failure { get; set; }
        public Func<ServiceBusReceivedMessage, Task>? BeforeAbandonReturns { get; set; }

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) =>
            RecordAsync("complete");

        public override async Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        {
            await RecordAsync("abandon");
            if (BeforeAbandonReturns is not null)
            {
                await BeforeAbandonReturns(message);
            }
        }

        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason,
            string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) => RecordAsync("dead_letter");

        private Task RecordAsync(string operation)
        {
            Operations.Add(operation);
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }
}
