using System.Diagnostics.Metrics;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Operations.Tests;

public class ObservationTests
{
    private sealed class PollClock : TimeProvider
    {
        private long _elapsed;
        public readonly TaskCompletionSource<TimeSpan> NextDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsed);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _elapsed, elapsed.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.FromSeconds(3)) NextDelay.TrySetResult(dueTime);
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("failure")]
    public async Task ACompletedFailureDoesNotBlockTheNextRead(string mode)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        services.AddRoute66Operations("app", o => o.Broker("depth", token =>
        {
            if (++calls > 1) return Task.FromResult<BrokerSample?>(new BrokerSample(4, null));
            token.Register(() => release.Task.Wait(TimeSpan.FromSeconds(5)));
            if (mode == "timeout") throw new TimeoutException();
            throw new IOException();
        }));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        try
        {
            await monitor.PollAsync(default);
            monitor.Get("depth")!.Availability.ShouldBe(Availability.Unavailable);
            await monitor.PollAsync(default);
            calls.ShouldBe(2);
            monitor.Get("depth")!.Broker!.Backlog.ShouldBe(4);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SlowSourcesCannotPostponeTheNextPollOfOtherReceivers(int seconds)
    {
        var clock = new PollClock();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddRoute66Operations("orders", options =>
        {
            options.JitterFraction = 0;
            options.StaleAfter = TimeSpan.FromSeconds(14);
            options.Broker("fast", _ => Task.FromResult<BrokerSample?>(new BrokerSample(1, 0)));
            options.Broker("slow", _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                return Task.FromResult<BrokerSample?>(new BrokerSample(10, 0));
            });
        });
        await using var provider = services.BuildServiceProvider();
        var poller = provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "OperationsPoller");
        await poller.StartAsync(default);
        var delay = await clock.NextDelay.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await poller.StopAsync(default);
        delay.ShouldBe(TimeSpan.FromSeconds(10 - seconds));
    }

    private sealed class UnreliableProbe(TimeProvider clock) : IReceivePathProbe, IWorkerProbe
    {
        public ReceivePathSnapshot ReceivePath { get; set; } = new();
        public string EndpointId => "board";
        public int ActiveCallbacks => 0;
        public string Kind => "worker";
        public TimeSpan Interval => TimeSpan.FromSeconds(1);
        public bool Fail { get; set; }
        public ReceiverSnapshot State { get; set; } = new("queue", ReceiverState.Starting, clock.GetUtcNow(), ReceiverCause.None);
        public WorkerSample Worker { get; set; } = new();
        public ReceiverSnapshot Snapshot => Fail ? throw new IOException("private") : State;
        public WorkerSample Read() => Fail ? throw new IOException("private") : Worker;
    }

    [Theory]
    [InlineAutoData(true, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(false, false)]
    public async Task PersistentReceiveErrorsShareOneRecoveryGracePeriod(bool required, bool failRead, Guid id)
    {
        await using var incident = new ReceiveIncident(required, id);
        this.Given(_ => incident.GivenAnIdleActiveReceiver())
            .When(_ => incident.WhenErrorsMeetBothThresholds())
            .Then(_ => incident.ThenTheCachedFaultIsVisible())
            .And(_ => incident.AndAnotherFailureCannotExtendGrace(failRead))
            .And(_ => incident.AndConfirmedIntakeRestoresHealth())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task ConfirmedIntakeBetweenPollsSeparatesTwoBurstsOfReceiveErrors(Guid id)
    {
        await using var incident = new ReceiveIncident(true, id);
        this.Given(_ => incident.GivenAnIdleActiveReceiver())
            .When(_ => incident.WhenIntakeSeparatesTwoBurstsBetweenPolls())
            .Then(_ => incident.ThenTheSecondBurstGetsItsOwnDurationAndGrace())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AnIdleMinuteBeforeTheCountThresholdDoesNotConsumeGrace(Guid id)
    {
        await using var incident = new ReceiveIncident(true, id);
        this.Given(_ => incident.GivenAnIdleActiveReceiver())
            .When(_ => incident.WhenAnotherErrorArrivesAfterAnIdleMinute())
            .Then(_ => incident.ThenTheCachedFaultIsVisible())
            .And(_ => incident.AndAnotherFailureCannotExtendGrace(false))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task IntakeBetweenPollsSeparatesAReceiveFailureFromAPressurePause(Guid id)
    {
        await using var incident = new ReceiveIncident(true, id);
        this.Given(_ => incident.GivenAnIdleActiveReceiver())
            .And(_ => incident.WhenErrorsMeetBothThresholds())
            .When(_ => incident.WhenConfirmedIntakeIsFollowedByPressure())
            .Then(_ => incident.ThenOnlyThePauseCountsTowardsGrace())
            .BDDfy();
    }

    private sealed class ReceiveIncident : IAsyncDisposable
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly UnreliableProbe _probe;
        private readonly ServiceProvider _provider;
        private readonly OperationsMonitor _monitor;
        private readonly bool _required;
        private readonly string _physical;
        private DateTimeOffset _crossed;

        public ReceiveIncident(bool required, Guid id)
        {
            _physical = id.ToString();
            _required = required;
            _probe = new UnreliableProbe(_clock);
            var services = new ServiceCollection().AddSingleton<TimeProvider>(_clock).AddSingleton<IReceiverProbe>(_probe);
            services.AddRoute66Operations("orders", options =>
            {
                options.Receiver("intake", "board", required);
                options.Broker("depth", _ => Task.FromResult<BrokerSample?>(new BrokerSample(0, 0)));
                options.ReceiveFailureThreshold = 2;
                options.ReceiveFailureDuration = TimeSpan.FromSeconds(5);
                options.RecoveryGrace = TimeSpan.FromSeconds(7);
            });
            _provider = services.BuildServiceProvider();
            _monitor = _provider.GetRequiredService<OperationsMonitor>();
        }

        public async Task GivenAnIdleActiveReceiver()
        {
            _probe.State = new(_physical, ReceiverState.Active, _clock.GetUtcNow(), ReceiverCause.None);
            _clock.Advance(TimeSpan.FromHours(1));
            _probe.ReceivePath = new ReceivePathSnapshot(1, _clock.GetUtcNow());
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _monitor.PollAsync(default);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
        }

        public async Task WhenErrorsMeetBothThresholds()
        {
            var start = _clock.GetUtcNow();
            _probe.ReceivePath = new ReceivePathSnapshot(2, start, start);
            _crossed = start.AddSeconds(5);
            await _monitor.PollAsync(default);
            _clock.Advance(TimeSpan.FromSeconds(4));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Healthy);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        public async Task WhenIntakeSeparatesTwoBurstsBetweenPolls()
        {
            _probe.ReceivePath = new ReceivePathSnapshot(2, _clock.GetUtcNow());
            await _monitor.PollAsync(default);
            _clock.Advance(TimeSpan.FromSeconds(2));
            var recovered = _clock.GetUtcNow();
            _clock.Advance(TimeSpan.FromSeconds(1));
            _probe.ReceivePath = new ReceivePathSnapshot(2, _clock.GetUtcNow(), recovered);
            _crossed = _clock.GetUtcNow().AddSeconds(5);
            await _monitor.PollAsync(default);
        }

        public async Task WhenAnotherErrorArrivesAfterAnIdleMinute()
        {
            _crossed = _clock.GetUtcNow();
            _probe.ReceivePath = new ReceivePathSnapshot(2, _probe.ReceivePath.FirstFailureAtUtc);
            await _monitor.PollAsync(default);
        }

        public async Task WhenConfirmedIntakeIsFollowedByPressure()
        {
            _clock.Advance(TimeSpan.FromSeconds(8));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Unhealthy);
            _probe.ReceivePath = new ReceivePathSnapshot(lastRecoveryAtUtc: _clock.GetUtcNow());
            _clock.Advance(TimeSpan.FromSeconds(1));
            _crossed = _clock.GetUtcNow();
            _probe.State = new(_physical, ReceiverState.Paused, _crossed, ReceiverCause.Pressure);
            await _monitor.PollAsync(default);
        }

        public void ThenOnlyThePauseCountsTowardsGrace()
        {
            _monitor.Get("intake")!.ChangedAt.ShouldBe(_crossed);
            _clock.Advance(TimeSpan.FromSeconds(6));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Degraded);
            _clock.Advance(TimeSpan.FromSeconds(1));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Unhealthy);
        }

        public void ThenTheSecondBurstGetsItsOwnDurationAndGrace()
        {
            _clock.Advance(TimeSpan.FromSeconds(4));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Healthy);
            _clock.Advance(TimeSpan.FromSeconds(1));
            _monitor.Get("intake")!.ChangedAt.ShouldBe(_crossed);
            _clock.Advance(TimeSpan.FromSeconds(6));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Degraded);
            _clock.Advance(TimeSpan.FromSeconds(1));
            _monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Unhealthy);
        }

        public async Task ThenTheCachedFaultIsVisible()
        {
            var observed = _monitor.Get("intake")!;
            observed.State.ShouldBe(ReceiverState.Active);
            observed.Reason.ShouldBe("receive_failed");
            observed.ChangedAt.ShouldBe(_crossed);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Degraded);
            using var listener = new MeterListener();
            var measurements = new Dictionary<string, double>();
            var meter = _provider.GetRequiredService<Route66Metrics>().Meter;
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter == meter && instrument.Name is "route66.receiver.receive_fault" or "route66.receiver.consecutive_errors")
                    owner.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                tags.ToArray().Single(t => t.Key == "route66.component").Value.ShouldBe("intake");
                tags.ToArray().Any(t => Equals(t.Value, _physical)).ShouldBeFalse();
                measurements.Add(instrument.Name, value);
            });
            listener.Start();
            listener.RecordObservableInstruments();
            measurements["route66.receiver.receive_fault"].ShouldBe(1);
            measurements["route66.receiver.consecutive_errors"].ShouldBe(2);
        }

        public async Task AndAnotherFailureCannotExtendGrace(bool failRead)
        {
            _clock.Advance(TimeSpan.FromSeconds(6));
            _probe.Fail = failRead;
            if (!failRead) _probe.State = new(_physical, ReceiverState.Recovering, _clock.GetUtcNow(), ReceiverCause.ReceiveFailed);
            await _monitor.PollAsync(default);
            _probe.Fail = false;
            _probe.State = new(_physical, ReceiverState.Active, _clock.GetUtcNow(), ReceiverCause.None);
            _probe.ReceivePath = new ReceivePathSnapshot(3, _probe.ReceivePath.FirstFailureAtUtc, _probe.ReceivePath.LastRecoveryAtUtc);
            await _monitor.PollAsync(default);
            _clock.Advance(TimeSpan.FromSeconds(1));
            _monitor.Get("intake")!.ChangedAt.ShouldBe(_crossed);
            (await Health(_provider, "ready")).Status.ShouldBe(_required ? HealthStatus.Unhealthy : HealthStatus.Degraded);
            (await Health(_provider, "live")).Status.ShouldBe(HealthStatus.Healthy);
        }

        public async Task AndConfirmedIntakeRestoresHealth()
        {
            _probe.ReceivePath = new ReceivePathSnapshot(lastRecoveryAtUtc: _clock.GetUtcNow());
            await _monitor.PollAsync(default);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
            _monitor.Get("intake")!.ChangedAt.ShouldBe(_clock.GetUtcNow());
            _clock.Advance(TimeSpan.FromSeconds(45));
            _monitor.Get("intake")!.ReceivePath.ShouldBeNull();
            _monitor.Get("intake")!.Reason.ShouldBe("stale");
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    [Theory]
    [InlineData(ReceiverState.Stopped)]
    [InlineData(ReceiverState.Starting)]
    public async Task StartupTimeIsNotChargedToTheFirstReceiveFailure(ReceiverState initial)
    {
        var clock = new FakeTimeProvider();
        var probe = new UnreliableProbe(clock) { State = new("queue", initial, clock.GetUtcNow(), ReceiverCause.None) };
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IReceiverProbe>(probe);
        services.AddRoute66Operations("orders", options => options.Receiver("intake", "board"));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        clock.Advance(TimeSpan.FromSeconds(15));
        probe.State = new("queue", ReceiverState.Active, clock.GetUtcNow(), ReceiverCause.None);
        probe.ReceivePath = new ReceivePathSnapshot(3, clock.GetUtcNow());
        await monitor.PollAsync(default);
        monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Healthy);
        clock.Advance(TimeSpan.FromSeconds(30));
        await monitor.PollAsync(default);
        monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Degraded);
        clock.Advance(TimeSpan.FromSeconds(30));
        monitor.Get("intake")!.Status.ShouldBe(ComponentStatus.Unhealthy);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, -1)]
    [InlineData(3, 86401)]
    public void InvalidReceiveThresholdsFailAtRegistration(int threshold, int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddRoute66Operations("orders", options =>
        {
            options.ReceiveFailureThreshold = threshold;
            options.ReceiveFailureDuration = TimeSpan.FromSeconds(seconds);
        }));
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("starting")]
    [InlineData("faulted")]
    [InlineData("invalid")]
    [InlineData("stale")]
    public async Task LosingObservationsCannotMakeAnUnreadyHostReady(string mode)
    {
        var clock = new FakeTimeProvider();
        var probe = new UnreliableProbe(clock);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IReceiverProbe>(probe).AddSingleton<IWorkerProbe>(probe);
        services.AddRoute66Operations("orders", options =>
        {
            if (mode == "worker") options.Worker("required", "worker");
            else options.Receiver("required", "board");
        });
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        if (mode is "faulted" or "invalid" or "stale")
        {
            probe.State = new("queue", ReceiverState.Active, clock.GetUtcNow(), ReceiverCause.None);
            await monitor.PollAsync(default);
            if (mode == "stale") clock.Advance(TimeSpan.FromSeconds(46));
            else
            {
                probe.State = mode == "invalid"
                    ? new("queue", ReceiverState.Paused, clock.GetUtcNow(), ReceiverCause.InvalidHandler)
                    : new("queue", ReceiverState.Faulted, clock.GetUtcNow(), ReceiverCause.ReceiveFailed);
                await monitor.PollAsync(default);
            }
        }
        else await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
        probe.Fail = true;
        await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
        (await Health(provider, "live")).Status.ShouldBe(HealthStatus.Healthy);
        probe.Fail = false;
        probe.State = new("queue", ReceiverState.Active, clock.GetUtcNow(), ReceiverCause.None);
        probe.Worker = new WorkerSample { LastSuccess = clock.GetUtcNow() };
        await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingLossCauseDoesNotRestartGrace(bool failRead)
    {
        var clock = new FakeTimeProvider();
        var probe = new UnreliableProbe(clock);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IReceiverProbe>(probe);
        services.AddRoute66Operations("orders", options => options.Receiver("board", "board"));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        probe.State = new("queue", ReceiverState.Active, clock.GetUtcNow(), ReceiverCause.None);
        await monitor.PollAsync(default);
        var lost = clock.GetUtcNow();
        probe.State = new("queue", ReceiverState.Recovering, lost, ReceiverCause.ConsumerCancelled);
        await monitor.PollAsync(default);
        clock.Advance(TimeSpan.FromSeconds(25));
        probe.Fail = failRead;
        probe.State = new("queue", ReceiverState.Paused, clock.GetUtcNow(), ReceiverCause.Pressure);
        await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Degraded);
        clock.Advance(TimeSpan.FromSeconds(6));
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
        monitor.Get("board")!.ChangedAt.ShouldBe(lost);
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("receiver")]
    public async Task InvalidProbeReadingsCannotConfirmReadiness(string kind)
    {
        var clock = new FakeTimeProvider();
        var probe = new UnreliableProbe(clock)
        {
            Worker = new WorkerSample { LastSuccess = clock.GetUtcNow().AddDays(1) },
            State = new("queue", ReceiverState.Active, clock.GetUtcNow().AddDays(1), ReceiverCause.None)
        };
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IReceiverProbe>(probe).AddSingleton<IWorkerProbe>(probe);
        services.AddRoute66Operations("orders", options =>
        {
            if (kind == "worker") options.Worker("primary", "worker");
            else options.Receiver("primary", "board");
        });
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        monitor.Get("primary")!.Availability.ShouldBe(Availability.Unavailable);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void IdleThenDisconnectedReceiversRecoverWithoutRestarting(bool named, Guid id)
    {
        using var incident = new ReceiverIncident(named, id);
        this.Given(_ => incident.GivenAnActiveQuietReceiver())
            .When(_ => incident.WhenItsConsumerIsCancelled())
            .Then(_ => incident.ThenOnlyReadinessChangesAfterGrace())
            .And(_ => incident.AndTheSubscriptionBecomesReadyAgain())
            .BDDfy();
    }

    private sealed class ReceiverIncident : IDisposable
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly Receiver _probe;
        private readonly ServiceProvider _provider;
        private OperationsMonitor Monitor => _provider.GetRequiredService<OperationsMonitor>();

        internal ReceiverIncident(bool named, Guid id)
        {
            _probe = new Receiver(named ? "order-board" : null, id.ToString(), _clock);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IReceiverProbe>(_probe);
            services.AddRoute66Operations("dinners", o =>
            {
                if (named) o.Receiver("board", "order-board");
                else o.UnnamedReceiver("board", id.ToString());
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
        }

        public async Task GivenAnActiveQuietReceiver()
        {
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
            await Monitor.PollAsync(default);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
            Monitor.Get("board")!.ActiveCallbacks.ShouldBe(0);
        }

        public async Task WhenItsConsumerIsCancelled()
        {
            _probe.Move(ReceiverState.Recovering, ReceiverCause.ConsumerCancelled);
            await Monitor.PollAsync(default);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Degraded);
        }

        public async Task ThenOnlyReadinessChangesAfterGrace()
        {
            _clock.Advance(TimeSpan.FromSeconds(31));
            await Monitor.PollAsync(default);
            var ready = await Health(_provider, "ready");
            ready.Status.ShouldBe(HealthStatus.Unhealthy);
            var data = JsonSerializer.Serialize(ready.Entries["route66.ready"].Data);
            data.ShouldContain("ConsumerCancelled");
            data.ShouldNotContain(_probe.Snapshot.Endpoint);
            (await Health(_provider, "live")).Status.ShouldBe(HealthStatus.Healthy);
        }

        public async Task AndTheSubscriptionBecomesReadyAgain()
        {
            _probe.Move(ReceiverState.Active);
            await Monitor.PollAsync(default);
            (await Health(_provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
            Monitor.Read().ShouldHaveSingleItem().ChangedAt.ShouldBe(_clock.GetUtcNow());
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class Receiver(string? id, string physical, TimeProvider clock) : IReceiverProbe
    {
        public string? EndpointId => id;
        public ReceiverSnapshot Snapshot { get; private set; } = new(physical, ReceiverState.Active, clock.GetUtcNow(), ReceiverCause.None);
        public int ActiveCallbacks { get; set; }
        public void Move(ReceiverState state, ReceiverCause cause = ReceiverCause.None) =>
            Snapshot = new ReceiverSnapshot(physical, state, clock.GetUtcNow(), cause);
    }

    private static Task<HealthReport> Health(IServiceProvider provider, string tag) =>
        provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(check => check.Tags.Contains(tag));

    [Theory]
    [InlineData(true, ReceiverCause.Pressure, HealthStatus.Degraded)]
    [InlineData(true, ReceiverCause.InvalidHandler, HealthStatus.Unhealthy)]
    [InlineData(false, ReceiverCause.InvalidHandler, HealthStatus.Degraded)]
    public async Task PressureHasAGracePeriodAndInvalidConfigurationDoesNot(bool required, ReceiverCause cause, HealthStatus expected)
    {
        var clock = new FakeTimeProvider();
        var probe = new Receiver("orders", "queue", clock);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IReceiverProbe>(probe);
        services.AddRoute66Operations("app", o => o.Receiver("board", "orders", required));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        probe.Move(ReceiverState.Recovering, ReceiverCause.StartFailed);
        await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(required ? HealthStatus.Unhealthy : HealthStatus.Degraded);
        probe.Move(ReceiverState.Active);
        await monitor.PollAsync(default);
        probe.Move(ReceiverState.Paused, cause);
        await monitor.PollAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(expected);
        clock.Advance(TimeSpan.FromSeconds(31));
        (await Health(provider, "ready")).Status.ShouldBe(required ? HealthStatus.Unhealthy : HealthStatus.Degraded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectAndProducerOnlyHostsNeedNoReceiversAndDrainOnStop(bool direct)
    {
        var services = new ServiceCollection();
        if (direct) services.AddRoute66(routes => routes.UseDirect(_ => { }));
        services.AddRoute66Operations("app");
        await using var provider = services.BuildServiceProvider();
        var poller = provider.GetServices<IHostedService>().Single(x => x.GetType().Name == "OperationsPoller");
        await poller.StartAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Healthy);
        await poller.StopAsync(default);
        (await Health(provider, "ready")).Status.ShouldBe(HealthStatus.Unhealthy);
        (await Health(provider, "live")).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerFreshnessIsIndependentOfProgress(bool fail)
    {
        var clock = new FakeTimeProvider();
        var worker = new WorkerProbe("dispatch", TimeSpan.FromSeconds(20));
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IWorkerProbe>(worker);
        services.AddRoute66Operations("app", o => o.Worker("worker", "dispatch"));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        monitor.Get("worker")!.Status.ShouldBe(ComponentStatus.Unknown);
        clock.Advance(TimeSpan.FromSeconds(31));
        monitor.Get("worker")!.Reason.ShouldBe("startup_timeout");
        worker.Succeeded(clock.GetUtcNow());
        await monitor.PollAsync(default);
        monitor.Get("worker")!.Status.ShouldBe(ComponentStatus.Healthy);
        monitor.Get("worker")!.Worker!.LastProgress.ShouldBeNull();
        if (fail) worker.Failed(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(fail ? 31 : 61));
        await monitor.PollAsync(default);
        monitor.Get("worker")!.Status.ShouldBe(ComponentStatus.Unhealthy);
        monitor.Get("worker")!.Reason.ShouldBe(fail ? "worker_failed" : "sweep_stale");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedAndFailedReadingsNeverBecomeZero(bool throws)
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddRoute66Operations("app", o =>
        {
            o.Work("unsupported", "unknown");
            o.Broker("depth", _ => ++calls == 1 ? Task.FromResult<BrokerSample?>(new BrokerSample(10, null)) :
                throws ? throw new Exception("private") : Task.FromResult<BrokerSample?>(null));
        });
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        monitor.Get("unsupported")!.Availability.ShouldBe(Availability.Unavailable);
        monitor.Get("depth")!.Broker!.Backlog.ShouldBe(10);
        var previous = monitor.Get("depth")!.ObservedAt;
        clock.Advance(TimeSpan.FromSeconds(10));
        await monitor.PollAsync(default);
        monitor.Get("depth")!.Broker.ShouldBeNull();
        monitor.Get("depth")!.ObservedAt.ShouldBe(previous);
        clock.Advance(TimeSpan.FromSeconds(36));
        monitor.Get("depth")!.Availability.ShouldBe(Availability.Stale);
        var ready = await Health(provider, "ready");
        ready.Status.ShouldBe(HealthStatus.Degraded);
        JsonSerializer.Serialize(ready.Entries["route66.ready"].Data).ShouldNotContain("private");
        calls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutAndShutdownDoNotStackStuckProbes(bool stop)
    {
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<BrokerSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddRoute66Operations("app", options => options.Broker("queue", _ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return pending.Task;
        }));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        using var cancel = new CancellationTokenSource();
        var poll = monitor.PollAsync(cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (stop)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(4));
            await poll.WaitAsync(TimeSpan.FromSeconds(3));
            monitor.Get("queue")!.Reason.ShouldBe("timeout");
        }
        await monitor.PollAsync(default);
        calls.ShouldBe(1);
        pending.SetResult(new BrokerSample(100, 10));
        monitor.Get("queue")!.Broker.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABlockingCancellationCallbackCannotDelayOtherObserversOrHostShutdown(bool stop)
    {
        var clock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<BrokerSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddRoute66Operations("app", o => o.Broker("queue", token =>
        {
            token.Register(() => release.Task.Wait(TimeSpan.FromSeconds(5)));
            started.TrySetResult();
            return release.Task;
        }));
        await using var provider = services.BuildServiceProvider();
        using var shutdown = new CancellationTokenSource();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        var poll = monitor.PollAsync(shutdown.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop)
            {
                await Task.Run(shutdown.Cancel).WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            else
            {
                await Task.Run(() => clock.Advance(TimeSpan.FromSeconds(4))).WaitAsync(TimeSpan.FromSeconds(2));
                await poll.WaitAsync(TimeSpan.FromSeconds(2));
                monitor.Get("queue")!.Reason.ShouldBe("timeout");
            }
        }
        finally
        {
            release.TrySetResult(null);
        }
    }

    [Theory]
    [AutoData]
    public async Task TimingUsesCompletedSamplesAndActualWorkTransitions(Guid owner)
    {
        var clock = new FakeTimeProvider();
        var probe = new Counts();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IWorkProbe>(probe);
        services.AddRoute66Operations(owner.ToString("N"), o =>
        {
            o.Work("jobs", "jobs");
            o.JitterFraction = 0;
            o.StaleAfter = TimeSpan.FromSeconds(14);
            o.Broker("depth", _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                return Task.FromResult<BrokerSample?>(new BrokerSample(1, null));
            });
        });
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        monitor.Get("depth")!.ObservedAt.ShouldBe(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(12));
        monitor.Get("depth")!.Availability.ShouldBe(Availability.Available);
        probe.Quarantined = 1;
        await monitor.PollAsync(default);
        var blocked = monitor.Get("jobs")!;
        blocked.Reason.ShouldBe("quarantined");
        blocked.ChangedAt.ShouldBe(blocked.ObservedAt!.Value);
        clock.Advance(TimeSpan.FromSeconds(5));
        probe.Quarantined = 0;
        await monitor.PollAsync(default);
        var recovered = monitor.Get("jobs")!;
        recovered.Status.ShouldBe(ComponentStatus.Healthy);
        recovered.ChangedAt.ShouldBe(recovered.ObservedAt!.Value);
    }

    private sealed class Counts : IWorkProbe
    {
        public string Kind => "jobs";
        public long Quarantined { get; set; }
        public int Calls { get; private set; }
        public Task<WorkSample?> ReadAsync(DateTimeOffset now, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<WorkSample?>(new WorkSample { Due = 10, OldestDue = now.AddMinutes(-4), Quarantined = Quarantined });
        }
    }

    [Theory]
    [AutoData]
    public async Task ScrapesObserveOnlyTheirOwnCachedReplicaAndSkipExpiredData(Guid id)
    {
        var clock = new FakeTimeProvider();
        var alias = "work-" + id.ToString("N");
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<IWorkProbe, Counts>();
        services.AddRoute66Operations("shared", o => o.Work(alias, "jobs", dueWarning: TimeSpan.FromMinutes(3)));
        await using var first = services.BuildServiceProvider();
        await using var second = services.BuildServiceProvider();
        var firstMonitor = first.GetRequiredService<OperationsMonitor>();
        await firstMonitor.PollAsync(default);
        firstMonitor.Get(alias)!.Reason.ShouldBe("overdue");
        var other = second.GetRequiredService<OperationsMonitor>();
        other.Get(alias)!.Work.ShouldBeNull();
        await other.PollAsync(default);
        using var listener = new MeterListener();
        var seen = new List<double>();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == first.GetRequiredService<Route66Metrics>().Meter && instrument.Name == "route66.work.due")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            tags.ToArray().Single(t => t.Key == "route66.component").Value.ShouldBe(alias);
            seen.Add(value);
        });
        listener.Start();
        listener.RecordObservableInstruments();
        listener.RecordObservableInstruments();
        clock.Advance(TimeSpan.FromSeconds(46));
        listener.RecordObservableInstruments();
        seen.ShouldBe(new double[] { 10, 10 });
        ((Counts)first.GetRequiredService<IWorkProbe>()).Calls.ShouldBe(1);
        ((Counts)second.GetRequiredService<IWorkProbe>()).Calls.ShouldBe(1);
    }
}
