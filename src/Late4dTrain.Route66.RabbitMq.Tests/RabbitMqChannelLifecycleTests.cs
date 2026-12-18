using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public partial class RabbitMqChannelLifecycleTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly ReceivedMessageProcessor _messages;
    private readonly Recorder _recorder = new();
    private string _noticeQueue = null!;
    private ushort _workers;
    private Exception? _error;

    public RabbitMqChannelLifecycleTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddRoute66(_ => { });
        _provider = services.BuildServiceProvider();
        _messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), _provider.GetRequiredService<HandlerRunner>());
    }

    public void Dispose() => _provider.Dispose();

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedInCode(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenRegisteringTheReceiverInCode())
            .Then(_ => ThenTheErrorShouldNameTheConcurrencySetting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedInConfiguration(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenRegisteringTheReceiverFromConfiguration())
            .Then(_ => ThenTheErrorShouldNameTheConcurrencySetting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData((ushort)0)]
    public void ZeroConcurrencyIsRejectedByTheLoop(ushort workers, string queue)
    {
        this.Given(_ => GivenANoticeQueueWithWorkers(queue, workers))
            .When(_ => WhenConstructingTheReceiveLoop())
            .Then(_ => ThenTheLoopShouldRejectTheWorkerCount())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task OneWorkerProcessesAndAcknowledgesADelivery(string messageId, ulong deliveryTag)
    {
        var channel = new TestChannel();
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);

        this.Given(_ => GivenASingleWorkerIsListening(loop))
            .When(_ => WhenANoticeArrives(channel, messageId, deliveryTag))
            .Then(_ => ThenTheChannelShouldUseOneWorkerAndOnePrefetch(channel))
            .And(_ => ThenTheNoticeShouldBeProcessedAndAcknowledged(channel, messageId, deliveryTag))
            .And(_ => ThenStoppingTheLoopShouldDisposeTheChannelOnce(loop, channel))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("resume")]
    [InlineAutoData("pause")]
    [InlineAutoData("stop")]
    public async Task PressureDrainsBeforeResumingUnlessTheOperatorTakesControl(string action, string queue)
    {
        var clock = new SupervisionClock();
        var first = new TestChannel();
        var replacement = new TestChannel();
        await using var connection = Connect(first, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 2, _messages, NullLogger.Instance, null, null, clock, 7);
        _recorder.OnNotice = _ => throw new BrokerOverloadedException("queue_full");
        await loop.StartAsync();
        first.Concurrency.ShouldBe((ushort)2);
        first.Prefetch.ShouldBe((ushort)7);
        first.BeforeRequeueReturns = () =>
        {
            loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
            loop.Snapshot.Cause.ShouldBe(ReceiverCause.Pressure);
            first.Disposals.ShouldBe(0);
            return Task.CompletedTask;
        };

        await DeliverAsync(first);
        var resume = await clock.NextAsync();
        first.Rejection!.Value.Requeue.ShouldBeTrue();
        first.Disposals.ShouldBe(1);
        if (action == "stop") await loop.StopAsync();
        if (action == "pause") await loop.PauseAsync();
        resume();
        if (action == "resume")
        {
            await UntilAsync(() => loop.Snapshot.State == ReceiverState.Active);
            replacement.Prefetch.ShouldBe((ushort)7);
        }
        else
        {
            loop.Snapshot.State.ShouldBe(action == "stop" ? ReceiverState.Stopped : ReceiverState.Paused);
            replacement.Consumer.ShouldBeNull();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ASubscriptionLossReusesTheRecoveredConsumerOrCreatesExactlyOneReplacement(bool sdkRecovered, string queue)
    {
        var clock = new SupervisionClock();
        var initial = new TestChannel();
        var replacement = new TestChannel();
        await using var connection = Connect(initial, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 2, _messages, NullLogger.Instance, null, null, clock);
        await loop.StartAsync();
        var active = loop.Snapshot;
        active.Endpoint.ShouldBe(queue);
        active.State.ShouldBe(ReceiverState.Active);
        await initial.Consumer!.HandleChannelShutdownAsync(initial, new ShutdownEventArgs(ShutdownInitiator.Library, 320, "closed"));
        await initial.Consumer.HandleBasicCancelAsync("tag");
        loop.Snapshot.State.ShouldBe(ReceiverState.Recovering);
        loop.Snapshot.ChangedAtUtc.ShouldBeGreaterThan(active.ChangedAtUtc);
        if (sdkRecovered)
        {
            await initial.Consumer.HandleBasicConsumeOkAsync("restored");
        }

        await clock.AdvanceNextAsync();
        await UntilAsync(() => loop.Snapshot.State == ReceiverState.Active);
        var current = sdkRecovered ? initial : replacement;
        current.Prefetch.ShouldBe((ushort)2);
        current.Concurrency.ShouldBe((ushort)2);
        initial.Disposals.ShouldBe(sdkRecovered ? 0 : 1);
        if (!sdkRecovered)
        {
            await initial.Consumer.HandleBasicCancelAsync("tag");
            loop.Snapshot.State.ShouldBe(ReceiverState.Active);
        }
        await DeliverAsync(current);
        current.Acknowledged.ShouldBe(17UL);
        await loop.StopAsync();
        current.CancelledTag.ShouldBe(sdkRecovered ? "restored" : "tag");
        loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
    }

    [Theory]
    [AutoData]
    public async Task LateRegistrationOfTheCancelledConsumerCannotMaskItsLoss(string queue)
    {
        var initial = new TestChannel();
        var replacement = new TestChannel();
        var clock = new SupervisionClock();
        await using var connection = Connect(initial, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 2, _messages, NullLogger.Instance, null, null, clock);
        await loop.StartAsync();
        // The first consume-ok callback can run after the cancellation on a second dispatch worker.
        await initial.Consumer!.HandleBasicCancelAsync("tag");
        await initial.Consumer.HandleBasicConsumeOkAsync("tag");
        loop.Snapshot.State.ShouldBe(ReceiverState.Recovering);
        await clock.AdvanceNextAsync();
        await UntilAsync(() => loop.Snapshot.State == ReceiverState.Active);
        initial.Disposals.ShouldBe(1);
        await DeliverAsync(replacement);
        replacement.Acknowledged.ShouldBe(17UL);
    }

    [Theory]
    [InlineAutoData("tag")]
    [InlineAutoData("restored")]
    public async Task SdkRecoveryCanReuseATagAndIgnoresStaleCancellationOfOtherTags(string recoveredTag, string queue)
    {
        var initial = new TestChannel();
        var clock = new SupervisionClock();
        await using var connection = Connect(initial);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 2, _messages, NullLogger.Instance, null, null, clock);
        await loop.StartAsync();
        await initial.Consumer!.HandleBasicConsumeOkAsync("tag");
        await initial.Consumer.HandleChannelShutdownAsync(initial, new ShutdownEventArgs(ShutdownInitiator.Library, 320, "closed"));
        await initial.Consumer.HandleBasicConsumeOkAsync(recoveredTag);
        var active = loop.Snapshot;
        active.State.ShouldBe(ReceiverState.Active);
        await initial.Consumer.HandleBasicCancelAsync(recoveredTag == "tag" ? "old" : "tag");
        loop.Snapshot.ShouldBeSameAs(active);
        await loop.StopAsync();
        initial.CancelledTag.ShouldBe(recoveredTag);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task PauseAndStopSuppressStaleRecovery(bool stop, string queue)
    {
        var initial = new TestChannel();
        var restarted = new TestChannel();
        var clock = new SupervisionClock();
        await using var connection = Connect(initial, restarted);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance, null, null, clock);
        await loop.StartAsync();
        await initial.Consumer!.HandleBasicCancelAsync("tag");
        var pending = await clock.NextAsync();
        await loop.PauseAsync();
        loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
        loop.Snapshot.Cause.ShouldBe(ReceiverCause.Pressure);
        if (stop)
        {
            await loop.StopAsync();
        }
        pending();
        await initial.Consumer.HandleBasicConsumeOkAsync("late");
        await initial.Consumer.HandleBasicCancelAsync("tag");
        loop.Snapshot.State.ShouldBe(stop ? ReceiverState.Stopped : ReceiverState.Paused);
        restarted.Consumer.ShouldBeNull();
        await loop.StartAsync();
        await DeliverAsync(restarted);
        _recorder.Attempts.ShouldBe(1);
    }

    [Theory]
    [AutoData]
    public async Task PressureDrainReleasesTheDeliveryExecutionContext(string queue)
    {
        var marker = new AsyncLocal<string?>();
        var observed = new TaskCompletionSource<(string? Marker, Activity? Activity)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = new TestChannel
        {
            BeforeCancelReturns = () =>
            {
                observed.SetResult((marker.Value, Activity.Current));
                return Task.CompletedTask;
            }
        };
        await using var connection = Connect(initial);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance);
        _recorder.OnNotice = _ => throw new BrokerOverloadedException("queue_full");
        await loop.StartAsync();
        marker.Value = queue;
        using var activity = new Activity("delivery").Start();
        await DeliverAsync(initial);
        var drain = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        drain.Marker.ShouldBeNull();
        drain.Activity.ShouldBeNull();
        marker.Value.ShouldBe(queue);
        Activity.Current.ShouldBeSameAs(activity);
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task OperatorCanInterruptTheAutomaticRestartDuringChannelSetup(bool stop, string queue)
    {
        var entered = Signal();
        var release = Signal();
        var clock = new SupervisionClock();
        var initial = new TestChannel();
        var replacement = new TestChannel
        {
            BeforeQosReturns = token =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            }
        };
        await using var connection = Connect(initial, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance, null, null, clock);
        _recorder.OnNotice = _ => throw new BrokerOverloadedException("queue_full");
        await loop.StartAsync();
        await DeliverAsync(initial);
        await clock.AdvanceNextAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await (stop ? loop.StopAsync() : loop.PauseAsync()).WaitAsync(TimeSpan.FromSeconds(5));
            replacement.Consumer.ShouldBeNull();
            replacement.Disposals.ShouldBe(1);
            loop.Snapshot.State.ShouldBe(stop ? ReceiverState.Stopped : ReceiverState.Paused);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [AutoData]
    public async Task OperatorPauseWaitsForAutomaticPressureDrain(string queue)
    {
        var settlement = Signal();
        var requeuing = Signal();
        var initial = new TestChannel
        {
            BeforeRequeueReturns = () =>
            {
                requeuing.TrySetResult();
                return settlement.Task;
            }
        };
        await using var connection = Connect(initial);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance);
        _recorder.OnNotice = _ => throw new BrokerOverloadedException("queue_full");
        await loop.StartAsync();
        var delivery = DeliverAsync(initial);
        try
        {
            await requeuing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pause = loop.PauseAsync();
            pause.IsCompleted.ShouldBeFalse();
            settlement.TrySetResult();
            await Task.WhenAll(pause, delivery).WaitAsync(TimeSpan.FromSeconds(5));
            initial.Disposals.ShouldBe(1);
            loop.ActiveCallbacks.ShouldBe(0);
            loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
        }
        finally
        {
            settlement.TrySetResult();
        }
    }

    [Theory]
    [AutoData]
    public async Task StopDuringAPauseDrainsTheCurrentCallbackWithoutRestarting(string queue)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recorder.OnNotice = token =>
        {
            entered.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        var initial = new TestChannel();
        var replacement = new TestChannel();
        await using var connection = Connect(initial, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(initial);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pause = loop.PauseAsync();
            loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
            var stop = loop.StopAsync();
            await initial.Consumer!.HandleBasicCancelAsync("tag");
            await loop.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
            loop.Snapshot.State.ShouldBe(ReceiverState.Stopping);
            finish.SetResult();
            await Task.WhenAll(delivery, pause, stop).WaitAsync(TimeSpan.FromSeconds(5));
            initial.Disposals.ShouldBe(1);
            initial.Acknowledged.ShouldBe(17UL);
            replacement.Consumer.ShouldBeNull();
            loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task RecoveryStopsAfterBoundedRetriesOrUncertainRetirement(bool uncertain, string queue)
    {
        var clock = new SupervisionClock();
        var initial = new TestChannel(uncertain ? nameof(IAsyncDisposable.DisposeAsync) : null);
        var failed = Enumerable.Range(0, 6).Select(_ => new TestChannel(nameof(IChannel.BasicConsumeAsync))).ToArray();
        var replacement = new TestChannel();
        await using var connection = Connect([initial, .. failed, replacement]);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance, null, null, clock);
        await loop.StartAsync();
        await initial.Consumer!.HandleBasicCancelAsync("tag");
        for (var attempt = 0; attempt < (uncertain ? 1 : 6); attempt++)
        {
            await clock.AdvanceNextAsync();
        }
        await UntilAsync(() => loop.Snapshot.State == ReceiverState.Faulted);
        if (uncertain)
        {
            loop.Snapshot.Cause.ShouldBe(ReceiverCause.RetirementFailed);
            (await Record.ExceptionAsync(() => loop.StartAsync())).ShouldBeOfType<InvalidOperationException>();
            failed.ShouldAllBe(channel => channel.Consumer == null && channel.Disposals == 0);
        }
        else
        {
            loop.Snapshot.Cause.ShouldBe(ReceiverCause.RecoveryFailed);
            failed.ShouldAllBe(channel => channel.Disposals == 1);
            await loop.StartAsync();
            await DeliverAsync(replacement);
            _recorder.Attempts.ShouldBe(1);
        }
    }

    [Theory]
    [AutoData]
    public async Task BrokenRequiredFactoryRequeuesThenPausesInsteadOfRecovering(string queue)
    {
        var services = new ServiceCollection();
        var broken = true;
        var activations = 0;
        services.AddTransient<IEventHandler<Notice>>(_ =>
        {
            activations++;
            return broken ? null! : _recorder;
        });
        services.AddRoute66(_ => { });
        await using var provider = services.BuildServiceProvider();
        var processor = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), null, null, null, null, [typeof(Notice)]);
        var initial = new TestChannel();
        var restarted = new TestChannel();
        await using var connection = Connect(initial, restarted);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, processor, NullLogger.Instance);
        await loop.StartAsync();
        initial.BeforeRequeueReturns = async () =>
        {
            initial.BeforeRequeueReturns = null;
            loop.Snapshot.Cause.ShouldBe(ReceiverCause.InvalidHandler);
            await DeliverAsync(initial, deliveryTag: 18);
            initial.Disposals.ShouldBe(0);
        };
        initial.BeforeCancelReturns = () => DeliverAsync(initial, deliveryTag: 19);
        await DeliverAsync(initial);
        initial.Rejection.ShouldBe((17UL, true));
        await UntilAsync(() => initial.Disposals == 1);
        activations.ShouldBe(1);
        initial.SettlementAttempts.ShouldBe(1);
        loop.Snapshot.State.ShouldBe(ReceiverState.Paused);
        loop.Snapshot.Cause.ShouldBe(ReceiverCause.InvalidHandler);
        await initial.Consumer!.HandleBasicCancelAsync("tag");
        broken = false;
        await loop.StartAsync();
        await DeliverAsync(restarted);
        restarted.Acknowledged.ShouldBe(17UL);
        _recorder.Attempts.ShouldBe(1);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready())
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    [Theory]
    [InlineAutoData("ack", "handled")]
    [InlineAutoData("requeue", "failed")]
    [InlineAutoData("reject", "rejected")]
    public async Task FailedSettlementReportsBothOutcomesAndNeverSettlesTwice(string operation, string result, string queue)
    {
        var metrics = _provider.GetRequiredService<Route66Metrics>();
        using var counter = new MetricCollector<long>(metrics.Meter, "route66.settlements");
        using var duration = new MetricCollector<double>(metrics.Meter, "messaging.process.duration");
        var channel = new TestChannel(operation == "ack" ? nameof(IChannel.BasicAckAsync) : nameof(IChannel.BasicRejectAsync));
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance, metrics);
        _recorder.FailFirst = operation == "requeue";
        await loop.StartAsync();
        var error = await Record.ExceptionAsync(() => DeliverAsync(channel, type: operation == "reject" ? "unknown" : "notice"));
        error.ShouldBeOfType<IOException>();
        channel.SettlementAttempts.ShouldBe(1);
        var tags = counter.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags;
        tags.ShouldContainKeyAndValue("route66.endpoint", queue);
        tags.ShouldContainKeyAndValue("route66.processing.result", result);
        tags.ShouldContainKeyAndValue("route66.settlement.operation", operation);
        tags.ShouldContainKeyAndValue("route66.settlement.outcome", "failed");
        duration.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags.ShouldContainKeyAndValue("error.type", typeof(IOException).FullName);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task RedeliveryAfterFailedAcknowledgementSkipsTheCommittedCallback(bool listenerFails, string queue)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddRoute66(routes => routes.UseOutbox(outbox => outbox.UseInMemoryStore()));
        await using var provider = services.BuildServiceProvider();
        var processor = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var first = new TestChannel(nameof(IChannel.BasicAckAsync));
        var second = new TestChannel();
        await using var connection = Connect(first, second);
        var metrics = provider.GetRequiredService<Route66Metrics>();
        using var listener = listenerFails ? new Testing.ThrowingMeterListener(metrics, "route66.settlements") : null;
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, processor, NullLogger.Instance, metrics);
        await loop.StartAsync();
        (await Record.ExceptionAsync(() => DeliverAsync(first))).ShouldBeOfType<IOException>();
        first.SettlementAttempts.ShouldBe(1);
        listener?.ThenTheListenerRan();
        await loop.StopAsync();
        await loop.StartAsync();
        await DeliverAsync(second, deliveryTag: 18);
        second.SettlementAttempts.ShouldBe(1);
        second.Acknowledged.ShouldBe(18UL);
        _recorder.Attempts.ShouldBe(1);
    }

    private void GivenANoticeQueueWithWorkers(string queue, ushort workers)
    {
        _noticeQueue = queue;
        _workers = workers;
    }

    private void WhenRegisteringTheReceiverInCode()
    {
        _error = Record.Exception(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRabbitMq("unused", broker =>
            {
                broker.MaxConcurrentMessages = _workers;
                broker.Receive<Notice>().From(_noticeQueue);
            })));
    }

    private void WhenRegisteringTheReceiverFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:ConnectionString"] = "unused",
            ["RabbitMq:MaxConcurrentMessages"] = _workers.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();

        _error = Record.Exception(() => new ServiceCollection().AddRoute66(configuration,
            routes => routes.UseRabbitMq(broker => broker.Receive<Notice>().From(_noticeQueue))));
    }

    private void WhenConstructingTheReceiveLoop()
    {
        using var connection = Connect();
        _error = Record.Exception(() => new RabbitMqReceiveLoop(connection, _noticeQueue, _workers, _messages, NullLogger.Instance));
    }

    private void ThenTheErrorShouldNameTheConcurrencySetting() =>
        _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(nameof(Route66RabbitMqOptions.MaxConcurrentMessages), Case.Sensitive);

    private void ThenTheLoopShouldRejectTheWorkerCount() =>
        _error.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe("maxConcurrentMessages");

    private static Task GivenASingleWorkerIsListening(RabbitMqReceiveLoop loop) => loop.StartAsync();

    private static Task WhenANoticeArrives(TestChannel channel, string messageId, ulong deliveryTag) =>
        DeliverAsync(channel, messageId: messageId, deliveryTag: deliveryTag);

    private static void ThenTheChannelShouldUseOneWorkerAndOnePrefetch(TestChannel channel)
    {
        channel.Concurrency.ShouldBe((ushort)1);
        channel.Prefetch.ShouldBe((ushort)1);
    }

    private void ThenTheNoticeShouldBeProcessedAndAcknowledged(TestChannel channel, string messageId, ulong deliveryTag)
    {
        _recorder.MessageId.ShouldBe(messageId);
        channel.Acknowledged.ShouldBe(deliveryTag);
    }

    private static async Task ThenStoppingTheLoopShouldDisposeTheChannelOnce(RabbitMqReceiveLoop loop, TestChannel channel)
    {
        await loop.StopAsync();
        channel.Disposals.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfiguredDeliveryDrainsUnlessTheBrokerCancelsIt(bool brokerCancels)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recorder.OnNotice = token =>
        {
            started.SetResult();
            return finish.Task.WaitAsync(token);
        };
        var channel = new TestChannel();
        using var broker = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(channel, broker.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = loop.StopAsync(deadline.Token);
            Assert.False(stop.IsCompleted);
            Assert.False(_recorder.Token.IsCancellationRequested);
            if (brokerCancels)
            {
                broker.Cancel();
            }
            else
            {
                finish.SetResult();
            }

            await Task.WhenAll(delivery, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, _recorder.Attempts);
            Assert.Equal(brokerCancels ? 0UL : 17UL, channel.Acknowledged);
            Assert.Equal(brokerCancels, channel.Rejection?.Requeue == true);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopDrainsRetriesUntilAStopDeadlineExpires(bool expire, bool concurrentStop)
    {
        var clock = new RetryClock();
        var services = new ServiceCollection();
        _recorder.FailFirst = true;
        services.AddSingleton<IEventHandler<Notice>>(_recorder);
        services.AddSingleton<TimeProvider>(clock);
        services.AddRoute66(routes => routes.UseRecoverability<Notice>(options =>
        {
            options.InitialDelay = options.MaxDelay = TimeSpan.FromMinutes(10);
            options.JitterRatio = 0;
            options.MaxRetries = 1;
        }));
        await using var provider = services.BuildServiceProvider();
        var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var channel = new TestChannel();
        var restarted = new TestChannel();
        await using var connection = Connect(channel, restarted);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(channel);
        var delay = await clock.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var deadline = new CancellationTokenSource();
        try
        {
            var firstStop = concurrentStop ? loop.StopAsync() : Task.CompletedTask;
            var stop = loop.StopAsync(deadline.Token);
            Assert.Equal(TimeSpan.FromMinutes(10), delay.Duration);
            Assert.False(stop.IsCompleted);
            Assert.False(delivery.IsCompleted);
            Assert.False(_recorder.Token.IsCancellationRequested);
            if (expire)
            {
                deadline.Cancel();
            }
            else
            {
                delay.Elapse();
            }

            await Task.WhenAll(firstStop, stop, delivery).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, channel.Disposals);
            Assert.Equal(expire ? 1 : 2, _recorder.Attempts);
            Assert.Equal(expire ? 0UL : 17UL, channel.Acknowledged);
            if (expire)
            {
                Assert.Equal((17UL, true), channel.Rejection.GetValueOrDefault());
            }
            else
            {
                Assert.Null(channel.Rejection);
            }
        }
        finally
        {
            // Release a stalled delay if the regression reappears, so fixture disposal can still finish.
            if (!delivery.IsCompleted)
            {
                delay.Elapse();
            }
        }

        await loop.StartAsync();
        deadline.Cancel();
        await DeliverAsync(restarted);
        Assert.Equal(17UL, restarted.Acknowledged);
        Assert.False(_recorder.Token.IsCancellationRequested);
    }

    private static Task DeliverAsync(TestChannel channel, CancellationToken cancellationToken = default,
        string messageId = "first", ulong deliveryTag = 17, string type = "notice")
    {
        var properties = new BasicProperties
        {
            MessageId = messageId,
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["cloudEvents_type"] = type }
        };
        return channel.Consumer!.HandleBasicDeliverAsync("tag", deliveryTag, false, "", "notices", properties,
            "{}"u8.ToArray(), cancellationToken);
    }

    [Theory]
    [InlineData(nameof(IChannel.BasicQosAsync), false)]
    [InlineData(nameof(IChannel.BasicQosAsync), true)]
    [InlineData(nameof(IChannel.BasicConsumeAsync), false)]
    [InlineData(nameof(IChannel.BasicConsumeAsync), true)]
    public async Task FailedReceiverSetupDisposesItsChannelAndAllowsRestart(string operation, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var failed = new TestChannel(operation, cancel ? cancellation : null);
        var retry = new TestChannel();
        await using var connection = Connect(failed, retry);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);

        await AssertFailureAsync(cancel, () => loop.StartAsync(cancellation.Token));
        Assert.Equal(1, failed.Disposals);
        await loop.StartAsync();
        Assert.NotNull(retry.Consumer);
        await loop.StopAsync();
        Assert.Equal(1, retry.Disposals);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task FailedCancelStillDrainsTheOldHandlerBeforeDisposingItsChannel(bool cancel, string queue)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recorder.OnNotice = _ =>
        {
            entered.SetResult();
            return finish.Task;
        };
        using var deadline = new CancellationTokenSource();
        var initial = new TestChannel(nameof(IChannel.BasicCancelAsync), cancel ? deadline : null);
        var replacement = new TestChannel();
        await using var connection = Connect(initial, replacement);
        await using var loop = new RabbitMqReceiveLoop(connection, queue, 1, _messages, NullLogger.Instance);
        await loop.StartAsync();
        var delivery = DeliverAsync(initial);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopping = loop.StopAsync(deadline.Token);
            initial.Disposals.ShouldBe(0);
            stopping.IsCompleted.ShouldBeFalse();
            _recorder.Token.IsCancellationRequested.ShouldBe(cancel);
            finish.SetResult();
            await delivery.WaitAsync(TimeSpan.FromSeconds(5));
            await AssertFailureAsync(cancel, () => stopping.WaitAsync(TimeSpan.FromSeconds(5)));
            initial.Disposals.ShouldBe(1);
            await loop.StartAsync();
            replacement.Consumer.ShouldNotBeNull();
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(nameof(IChannel.BasicCancelAsync), false)]
    [InlineData(nameof(IChannel.BasicCancelAsync), true)]
    [InlineData(nameof(IChannel.CloseAsync), false)]
    [InlineData(nameof(IChannel.CloseAsync), true)]
    public async Task FailedStopStillDisposesTheChannelExactlyOnce(string operation, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var channel = new TestChannel(operation, cancel ? cancellation : null);
        await using var connection = Connect(channel);
        await using var loop = new RabbitMqReceiveLoop(connection, "notices", 1, _messages, NullLogger.Instance);
        await loop.StartAsync();

        await AssertFailureAsync(cancel, () => loop.StopAsync(cancellation.Token));
        Assert.Equal(1, channel.Disposals);
        await loop.StopAsync();
        Assert.Equal(1, channel.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReplyConsumerSetupDisposesItsChannelAndTheNextQueryUsesANewOne(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var failed = new TestChannel(nameof(IChannel.BasicConsumeAsync), cancel ? cancellation : null);
        var retry = new TestChannel();
        await using var connection = Connect(failed, retry);
        await using (var queries = new RabbitMqQueryChannel(connection, new PendingQueries()))
        {
            await AssertFailureAsync(cancel, () => queries.PublishAsync("orders", new BasicProperties(), default, cancellation.Token));
            Assert.Equal(1, failed.Disposals);
            await queries.PublishAsync("orders", new BasicProperties(), default);
            Assert.Equal(1, retry.Publishes);
        }
        Assert.Equal(1, retry.Disposals);
    }

    private static async Task AssertFailureAsync(bool cancel, Func<Task> action)
    {
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(action);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(action);
        }
    }

    public sealed record Notice : IEvent;

    private sealed class SupervisionClock : TimeProvider
    {
        private readonly Channel<Action> _timers = Channel.CreateUnbounded<Action>();
        private long _ticks;
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Increment(ref _ticks));
        public Task<Action> NextAsync() => _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task AdvanceNextAsync() => (await NextAsync())();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timers.Writer.TryWrite(() => callback(state));
            return timer;
        }
    }

    private sealed class RetryClock : TimeProvider
    {
        public TaskCompletionSource<(TimeSpan Duration, Action Elapse)> Pending { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Pending.SetResult((dueTime, () => callback(state)));
            return timer;
        }
    }

    private sealed class Recorder : IEventHandler<Notice>
    {
        public string? MessageId { get; private set; }
        public int Attempts { get; private set; }
        public bool FailFirst { get; set; }
        public CancellationToken Token { get; private set; }
        public Func<CancellationToken, Task>? OnNotice { get; set; }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            MessageId = context.MessageId;
            Token = cancellationToken;
            if (++Attempts == 1 && FailFirst)
            {
                throw new IOException("Temporary failure");
            }

            return OnNotice?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }
    }

    private static RabbitMqConnection Connect(params TestChannel[] channels)
    {
        var available = new Queue<TestChannel>(channels);
        var connection = Proxy.For<IConnection>((method, args) => method switch
        {
            nameof(IConnection.CreateChannelAsync) => Task.FromResult(available.Dequeue().Open((CreateChannelOptions)args[0]!)),
            nameof(IConnection.CloseAsync) => Task.CompletedTask,
            nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
            _ => throw new InvalidOperationException($"Unexpected connection call to {method}.")
        });
        var factory = Proxy.For<IConnectionFactory>((method, _) => method == nameof(IConnectionFactory.CreateConnectionAsync)
            ? Task.FromResult(connection)
            : throw new InvalidOperationException($"Unexpected factory call to {method}."));
        return new RabbitMqConnection(factory);
    }

    private sealed class TestChannel(string? failureAt = null, CancellationTokenSource? cancellation = null)
    {
        public ushort? Concurrency { get; private set; }
        public ushort Prefetch { get; private set; }
        public IAsyncBasicConsumer? Consumer { get; private set; }
        public ulong Acknowledged { get; private set; }
        public (ulong DeliveryTag, bool Requeue)? Rejection { get; private set; }
        public int Disposals { get; private set; }
        public int Publishes { get; private set; }
        public int SettlementAttempts { get; private set; }
        public string? CancelledTag { get; private set; }
        public Func<CancellationToken, Task>? BeforeQosReturns { get; init; }
        public Func<Task>? BeforeRequeueReturns { get; set; }
        public Func<Task>? BeforeCancelReturns { get; set; }

        public IChannel Open(CreateChannelOptions options)
        {
            Concurrency = options.ConsumerDispatchConcurrency;
            return Proxy.For<IChannel>(Call);
        }

        private object Call(string method, object?[] args)
        {
            if (method is nameof(IChannel.BasicAckAsync) or nameof(IChannel.BasicRejectAsync))
            {
                SettlementAttempts++;
            }
            if (method == failureAt)
            {
                cancellation?.Cancel();
                if (args.LastOrDefault() is CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                }
                throw new IOException(method);
            }

            switch (method)
            {
                case "get_IsOpen":
                    return Disposals == 0;
                case nameof(IChannel.BasicQosAsync):
                    Prefetch = (ushort)args[1]!;
                    return BeforeQosReturns?.Invoke((CancellationToken)args[^1]!) ?? Task.CompletedTask;
                case nameof(IChannel.BasicConsumeAsync):
                    Consumer = args.OfType<IAsyncBasicConsumer>().Single();
                    return Task.FromResult("tag");
                case nameof(IChannel.BasicAckAsync):
                    Acknowledged = (ulong)args[0]!;
                    return ValueTask.CompletedTask;
                case nameof(IChannel.BasicRejectAsync):
                    Rejection = ((ulong)args[0]!, (bool)args[1]!);
                    return BeforeRequeueReturns is null ? ValueTask.CompletedTask : new ValueTask(BeforeRequeueReturns());
                case nameof(IChannel.BasicPublishAsync):
                    Publishes++;
                    return ValueTask.CompletedTask;
                case nameof(IChannel.BasicCancelAsync):
                    CancelledTag = (string)args[0]!;
                    return BeforeCancelReturns?.Invoke() ?? Task.CompletedTask;
                case nameof(IChannel.CloseAsync):
                    return Task.CompletedTask;
                case nameof(IAsyncDisposable.DisposeAsync):
                    Disposals++;
                    return ValueTask.CompletedTask;
                default:
                    throw new InvalidOperationException($"Unexpected channel call to {method}.");
            }
        }
    }

    public class Proxy : DispatchProxy
    {
        private Func<string, object?[], object?> _call = null!;

        public static T For<T>(Func<string, object?[], object?> call) where T : class
        {
            var proxy = Create<T, Proxy>();
            ((Proxy)(object)proxy)._call = call;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _call(method!.Name, args!);
    }
}
