using System.Diagnostics.Metrics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class CapacityTests
{
    [Theory]
    [InlineAutoData("route66.admission.available")]
    [InlineAutoData("route66.admission.inflight")]
    [InlineAutoData("route66.admission.queued")]
    [InlineAutoData("route66.admission.wait.duration")]
    [InlineAutoData("route66.admission.rejected")]
    [InlineAutoData("route66.circuit.transitions")]
    [InlineAutoData("route66.broker.throttled")]
    [InlineAutoData("messaging.client.sent.messages")]
    [InlineAutoData("messaging.client.operation.duration")]
    public async Task FailingMeterListenersCannotBreakPublisherProgress(string instrument, string destination)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, owner) =>
        {
            if (published.Meter == meter && published.Name == instrument) owner.EnableMeasurementEvents(published);
        };
        var observed = 0;
        void Fail()
        {
            Interlocked.Increment(ref observed);
            throw new InvalidOperationException("Faulty meter listener");
        }
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
        listener.Start();

        var options = new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 1, FailureThreshold = 1 };
        using var gate = new DestinationGate("test", destination, options, metrics, TimeProvider.System);
        using var first = await gate.EnterAsync(default);
        var waiting = gate.EnterAsync(default);
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => gate.EnterAsync(default));
        first.Success();
        first.Dispose();
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        (await MessageSendTelemetry.RecordAsync(metrics, "test", "publish", destination, _ => Task.FromResult(true))).ShouldBeTrue();
        var failure = new TimeoutException();
        var result = await Assert.ThrowsAsync<TimeoutException>(() =>
            MessageSendTelemetry.RecordAsync(metrics, "test", "publish", destination, _ => Task.FromException(failure)));
        result.ShouldBeSameAs(failure);
        next.Failure(throttled: true);
        next.Dispose();
        (await Assert.ThrowsAsync<BrokerOverloadedException>(() => gate.EnterAsync(default))).Reason.ShouldBe("circuit_open");
        observed.ShouldBeGreaterThan(0);
    }

    [Theory, AutoData]
    public async Task CounterBalancesReturnToZeroAfterCancellationAndShutdown(string destination)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        using var permits = new MetricCollector<long>(metrics.AdmissionAvailable);
        using var active = new MetricCollector<long>(metrics.AdmissionInFlight);
        using var queued = new MetricCollector<long>(metrics.AdmissionQueued);
        using var rejected = new MetricCollector<long>(metrics.AdmissionRejected);
        using var throttled = new MetricCollector<long>(metrics.BrokerThrottled);
        var settings = new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 1, FailureThreshold = 1 };
        using var gate = new DestinationGate("test", destination, settings, metrics, TimeProvider.System);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => gate.EnterAsync(cancelled.Token));
        using var lease = await gate.EnterAsync(default);
        var pending = gate.EnterAsync(default);
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => gate.EnterAsync(default));
        lease.Failure(throttled: true);
        lease.Dispose();
        lease.Dispose();
        await Assert.ThrowsAsync<BrokerOverloadedException>(() => pending);
        gate.Dispose();
        permits.GetMeasurementSnapshot().Sum(m => m.Value).ShouldBe(0);
        active.GetMeasurementSnapshot().Select(m => m.Value).ShouldBe(new long[] { 1, -1 });
        queued.GetMeasurementSnapshot().Select(m => m.Value).ShouldBe(new long[] { 1, -1 });
        rejected.GetMeasurementSnapshot().Count.ShouldBe(2);
        throttled.GetMeasurementSnapshot().Single().Value.ShouldBe(1);
    }

    [Theory, AutoData]
    public async Task ConcurrentAdmissionsNeverReportMoreThanTheConfiguredSlots(string destination)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        using var active = new MetricCollector<long>(metrics.AdmissionInFlight);
        using var waiting = new MetricCollector<long>(metrics.AdmissionQueued);
        var options = new BrokerCapacityOptions { MaxInFlight = 2, QueueLimit = 4 };
        using var gate = new DestinationGate("test", destination, options, metrics, TimeProvider.System);
        using var blocker = await gate.EnterAsync(default);
        using var second = await gate.EnterAsync(default);
        var callers = Enumerable.Range(0, options.MaxInFlight + options.QueueLimit).Select(async _ =>
        {
            for (var i = 0; i < 50; i++)
            {
                try
                {
                    using var slot = await gate.EnterAsync(default);
                    await Task.Yield();
                    slot.Success();
                }
                catch (BrokerOverloadedException error) when (error.Reason == "queue_full")
                {
                    await Task.Yield();
                }
            }
        }).ToArray();
        blocker.Dispose();
        second.Dispose();
        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(10));

        static void Check(MetricCollector<long> counter, int limit)
        {
            long value = 0, maximum = 0;
            foreach (var sample in counter.GetMeasurementSnapshot())
            {
                value += sample.Value;
                value.ShouldBeInRange(0L, limit);
                maximum = Math.Max(maximum, value);
            }
            maximum.ShouldBe((long)limit);
            value.ShouldBe(0);
        }

        Check(active, options.MaxInFlight);
        Check(waiting, options.QueueLimit);
    }

    [Theory, AutoData]
    public void AdmissionIsFifoAndBounded(CapacityFixture fixture, string destination)
    {
        this.Given(_ => fixture.GivenOneSlot(destination))
            .When(_ => fixture.WhenTheQueueFills())
            .Then(_ => fixture.ThenOnlyTheHeadCanEnter())
            .And(_ => fixture.AndShutdownWakesRemainingCallers())
            .BDDfy();
    }

    [Theory, AutoData]
    public async Task FractionalRemainingDeadlineAllowsTheCurrentCallerToRelease(string destination)
    {
        var options = new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 1, AdmissionTimeout = TimeSpan.FromMilliseconds(1) };
        using var gate = new DestinationGate("test", destination, options, Route66Metrics.Shared, new FractionalClock());
        using var current = await gate.EnterAsync(default);
        var pending = gate.EnterAsync(default);
        pending.IsCompleted.ShouldBeFalse();
        current.Dispose();
        using var next = await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Simulate 100 microseconds of work between timestamp reads. The outstanding timer is
    // deterministic, so only releasing the first slot can wake the caller before the deadline.
    private sealed class FractionalClock : TimeProvider
    {
        private readonly FakeTimeProvider _timers = new();
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerMillisecond / 10);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timers.CreateTimer(callback, state, dueTime, period);
    }

    [Theory, AutoData]
    public async Task AdmissionUsesOneDeadlineAndChargesEveryItem(string destination)
    {
        var clock = new FakeTimeProvider();
        var options = new BrokerCapacityOptions { Burst = 2, RatePerSecond = 2, AdmissionTimeout = TimeSpan.FromMilliseconds(750) };
        using var gate = new DestinationGate("test", destination, options, Route66Metrics.Shared, clock);
        options.RatePerSecond = 0;
        using (await gate.EnterAsync(default, 2)) { }
        (await Should.ThrowAsync<BrokerOverloadedException>(() => gate.EnterAsync(default, 3))).Reason.ShouldBe("batch_too_large");
        var waiting = gate.EnterAsync(default);
        clock.Advance(TimeSpan.FromMilliseconds(499));
        waiting.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var tooLate = gate.EnterAsync(default, 2);
        clock.Advance(TimeSpan.FromMilliseconds(750));
        (await Should.ThrowAsync<BrokerOverloadedException>(() => tooLate)).Reason.ShouldBe("timeout");
    }

    [Theory, AutoData]
    public async Task AStaleSuccessCannotCloseTheCircuitOrLetTwoProbesThrough(string destination)
    {
        var clock = new FakeTimeProvider();
        var options = new BrokerCapacityOptions
        {
            MaxInFlight = 2,
            QueueLimit = 1,
            FailureThreshold = 2,
            FailureWindow = TimeSpan.FromSeconds(10),
            BreakDuration = TimeSpan.FromSeconds(2),
            JitterFraction = 0
        };
        using var gate = new DestinationGate("test", destination, options, Route66Metrics.Shared, clock);
        using (var old = await gate.EnterAsync(default)) old.Failure();
        clock.Advance(options.FailureWindow);
        using (var first = await gate.EnterAsync(default)) first.Failure();
        using var stale = await gate.EnterAsync(default);
        using var second = await gate.EnterAsync(default);
        var waiting = gate.EnterAsync(default);
        second.Failure(throttled: true);
        second.Dispose();
        var rejected = await Should.ThrowAsync<BrokerOverloadedException>(() => waiting);
        rejected.Reason.ShouldBe("circuit_open");
        rejected.RetryAfter.ShouldBe(options.BreakDuration);
        stale.Success();
        stale.Dispose();
        clock.Advance(TimeSpan.FromTicks(1));
        var remaining = await Should.ThrowAsync<BrokerOverloadedException>(() => gate.EnterAsync(default));
        remaining.Reason.ShouldBe("circuit_open");
        remaining.RetryAfter.ShouldBe(options.BreakDuration);
        clock.Advance(options.BreakDuration - TimeSpan.FromTicks(1));
        using (await gate.EnterAsync(default)) { } // Cancelled before reaching the broker.
        using (var probe = await gate.EnterAsync(default))
        {
            (await Should.ThrowAsync<BrokerOverloadedException>(() => gate.EnterAsync(default))).Reason.ShouldBe("circuit_open");
            probe.Success();
        }
        using var single = await gate.EnterAsync(default);
        var queued = gate.EnterAsync(default);
        queued.IsCompleted.ShouldBeFalse();
        single.Success();
        single.Dispose();
        using var slot1 = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        using var slot2 = await gate.EnterAsync(default);
    }

    [Theory]
    [InlineData("Capacity:MaxInFlight", "0", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:QueueLimit", "-1", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:RatePerSecond", "1", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:JitterFraction", "NaN", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:AdmissionTimeout", "00:00:00", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:FailureThreshold", "0", typeof(ArgumentOutOfRangeException))]
    [InlineData("Capacity:Unknown", "1", typeof(InvalidOperationException))]
    [InlineData("Capacity", "true", typeof(InvalidOperationException))]
    [InlineData("Capacity:Burst:Nested", "1", typeof(InvalidOperationException))]
    public void MalformedLimitsAreNeverIgnored(string key, string value, Type expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        Record.Exception(() => config.GetBrokerCapacity()).ShouldBeOfType(expected);
    }

    public sealed class CapacityFixture
    {
        private DestinationGate _gate = null!;
        private AdmissionLease _first = null!;
        private Task<AdmissionLease> _head = null!;
        private Task<AdmissionLease> _last = null!;

        public async Task GivenOneSlot(string destination)
        {
            var options = new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 2 };
            _gate = new DestinationGate("test", destination, options, Route66Metrics.Shared, TimeProvider.System);
            _first = await _gate.EnterAsync(default);
        }

        public async Task WhenTheQueueFills()
        {
            using var cancelled = new CancellationTokenSource();
            var early = _gate.EnterAsync(cancelled.Token);
            _head = _gate.EnterAsync(default);
            (await Should.ThrowAsync<BrokerOverloadedException>(() => _gate.EnterAsync(default))).Reason.ShouldBe("queue_full");
            cancelled.Cancel();
            (await Record.ExceptionAsync(() => early)).ShouldBeOfType<TaskCanceledException>();
            _last = _gate.EnterAsync(default);
            _first.Dispose();
            _first.Dispose();
        }

        public async Task ThenOnlyTheHeadCanEnter()
        {
            await _head.WaitAsync(TimeSpan.FromSeconds(5));
            _last.IsCompleted.ShouldBeFalse();
        }

        public async Task AndShutdownWakesRemainingCallers()
        {
            _gate.Dispose();
            await Should.ThrowAsync<ObjectDisposedException>(() => _last);
            (await _head).Dispose();
            await Should.ThrowAsync<ObjectDisposedException>(() => _gate.EnterAsync(default));
        }
    }
}
