using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaDeadlineRecoveryTests
{
    [Theory]
    [InlineData(0, 1, 5, 5, 5)]
    [InlineData(1, 0, 5, 5, 5)]
    [InlineData(1, 7, 5, 5, 5)]
    [InlineData(1, 1, 5, 2, 5)]
    [InlineData(1, 1, 5, 5, 0)]
    public void InvalidTimerBudgetsAreRejected(int count, int delay, int age, int lease, int timeout) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SagaDeadlinePolicy(count,
            TimeSpan.FromMilliseconds(delay), TimeSpan.FromMilliseconds(age),
            TimeSpan.FromMilliseconds(lease), TimeSpan.FromMilliseconds(timeout)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitDeadlineOptionsRequireMaintenanceSupport(bool configure)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseSagas(options =>
        {
            options.UseStore(new SagaFixture.RacingSagaStateStore(new InMemorySagaStateStore(), SagaFixture.RacingSagaStateStore.Race.Insert));
            if (configure) options.DeadlinePolicy = SagaDeadlinePolicy.Default;
        }));
        await using var provider = services.BuildServiceProvider();
        if (configure)
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<SagaSettings>())
                .Message.ShouldContain("ISagaMaintenanceQuery");
        else provider.GetRequiredService<SagaSettings>().ShouldNotBeNull();
    }

    [Theory]
    [InlineAutoData("renew")]
    [InlineAutoData("timeout")]
    [InlineAutoData("replaced")]
    public async Task OnlyTheLastRenewedLeaseMaySave(string mode, Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenABlockedContinuation(mode))
            .When(_ => scenario.WhenTheClockAdvancesThroughTheCallback())
            .Then(_ => scenario.ThenOnlyAValidLeaseCommitted())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AnotherDueTimerCannotInvalidateAHealthyLeaseOnTheSameInstance(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenABlockedContinuation("renew"))
            .When(_ => scenario.WhenAnotherWorkerSeesTheSecondTimerBecomeDue())
            .Then(_ => scenario.ThenBothTimersCommitOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task CancellationDuringRenewalCannotBeMistakenForAnOrdinaryConflict(Guid id)
    {
        using var stop = new CancellationTokenSource();
        var store = new StalledRenewalStore();
        await using var scenario = new Scenario(id, store);
        this.Given(_ => scenario.GivenABlockedContinuation("renew", stop.Token))
            .When(_ => scenario.WhenRenewalIsCancelled(store, stop))
            .Then(_ => scenario.ThenTheWorkerReportsCancellation(stop.Token))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AStalledRenewalCannotHoldTheWorkerPastItsBudget(bool executionTimeout, Guid id)
    {
        var store = new StalledRenewalStore();
        await using var scenario = new Scenario(id, store);
        this.Given(_ => scenario.GivenABlockedContinuation("renew"))
            .When(_ => scenario.WhenRenewalStopsResponding(store, executionTimeout))
            .Then(_ => scenario.ThenAnotherDeadlineProceeds(store))
            .BDDfy();
    }

    public sealed class StalledRenewalStore : InMemorySagaStateStore, ISagaStateStore
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        Task<string> ISagaStateStore.UpdateAsync(string name, string key, SagaRecord record, string version, CancellationToken token)
        {
            // Allow the claim, but withhold the renewal response even if the caller cancels.
            if (Interlocked.Increment(ref _writes) != 2) return UpdateAsync(name, key, record, version, token);
            Entered.SetResult();
            return Response.Task;
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AFailedTimerHasAnIndependentAttemptAndAgeBudget(bool expire, Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAFailingTimer())
            .When(_ => scenario.WhenTheRetryBecomesDue(expire))
            .Then(_ => scenario.ThenTheFailedTimerAloneIsQuarantined(expire))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AnInvalidConversionCannotChangeStateOrBlockTheNextTimer(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoDeadlinesAndOneMissingMapping())
            .When(_ => scenario.WhenTheConverterFails())
            .Then(_ => scenario.ThenOnlyTheSecondTimerRan("conversion"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AnUnmappedDeadlineDoesNotStarveAnotherDueTimer(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoDeadlinesAndOneMissingMapping())
            .When(_ => scenario.WhenTheWorkerSweepsTwice())
            .Then(_ => scenario.ThenOnlyTheSecondTimerRan("mapping"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AQuarantineWithoutAnAttemptCannotProduceAnUnreadableResumeAudit(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoDeadlinesAndOneMissingMapping())
            .When(_ => scenario.WhenAQuarantineHasLostItsAttemptCount())
            .Then(_ => scenario.ThenResumeRejectsTheInvalidRecordWithoutWriting())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("disabled")]
    [InlineAutoData("healthy")]
    [InlineAutoData("throwing")]
    public async Task AResumedTimerRunsOnceWithAnyListener(string listener, Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoDeadlinesAndOneMissingMapping())
            .When(_ => scenario.WhenAListenerObservesResume(listener))
            .Then(_ => scenario.ThenTheResumedTimerCommittedOnce())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("name")]
    [InlineAutoData("correlation")]
    public async Task RejectedDeadlinesPreserveThePreviousHistory(string invalid, Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAnOrder())
            .When(_ => scenario.WhenAnInvalidTimerIsRejected(invalid))
            .Then(_ => scenario.ThenAValidDeliveryCanContinue())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AnEscapedContextCannotReportASuccessfulSend(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAnOrder())
            .When(_ => scenario.WhenTheHandlerUsesTheClosedContext())
            .Then(_ => scenario.ThenEveryLateOperationFailed())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AMessageBeingCapturedAsTheCallbackReturnsFailsVisibly(Guid id)
    {
        await using var scenario = new Scenario(id) { Mode = "closing" };
        this.Given(_ => scenario.GivenAnOrder())
            .When(_ => scenario.WhenSerializationCompletesAfterClosure())
            .Then(_ => scenario.ThenTheMessageWasRejected())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AListenerCannotChangeSagaOutcomes(Guid id)
    {
        var metrics = new Route66Metrics();
        using var meter = metrics.Meter;
        var saga = SagaMetrics.For(metrics);
        using var listener = new MeterListener();
        var calls = 0;
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter == meter && instrument.Name.StartsWith("route66.saga.", StringComparison.Ordinal))
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => { calls++; throw new IOException(); });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { calls++; throw new IOException(); });
        listener.Start();
        saga.Conflict(id.ToString());
        saga.Skipped(id.ToString(), SagaMetrics.AlreadyHandled);
        saga.Recovery("deadline_executed");
        saga.RetryAge(1);
        calls.ShouldBe(4);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("order\nid")]
    [InlineData(null)]
    public void InvalidMetadataCannotBecomeUnrecoverableWork(string? correlation)
    {
        var metadata = new MessageMetadata("id", correlation ?? "\uD800", null);
        Assert.Throws<ArgumentException>(() => UnsentMessages.Event(new Wake(1), metadata, "receipt"));
    }

    public sealed record Open : IEvent;
    public sealed record Wake(int Value) : IEvent;
    public sealed record Forward : ICommand;

    public sealed class PausedMessage(Scenario scenario) : IEvent
    {
        public int Value
        {
            get
            {
                scenario.Entered.TrySetResult();
                return scenario.Release.Task.Wait(TimeSpan.FromSeconds(5)) ? 1 : throw new TimeoutException();
            }
        }
    }

    public sealed class State
    {
        public int Total { get; set; }
    }

    public sealed class Workflow(Scenario scenario) : IStartSagaHandler<State, Open>, IContinueSagaHandler<State, Wake>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            scenario.Captured = context;
            context.SetDeadline("first", scenario.Now, new Wake(1));
            context.SetDeadline("second", scenario.Now.AddSeconds(1), new Wake(2));
            return scenario.Mode == "closing" ? scenario.BeginBackgroundCapture() : Task.CompletedTask;
        }

        public async Task HandleAsync(ISagaContext<State, Wake> context, CancellationToken token)
        {
            if (scenario.Mode == "name")
                context.SetDeadline("invalid\uD800", scenario.Now, new Wake(3));
            scenario.Runs.Add((context.MessageId, context.Message.Value));
            if (context.Message.Value == 1 && scenario.Mode == "failure") throw new IOException("private");
            if (context.Message.Value == 1 && scenario.Mode is "renew" or "timeout" or "replaced")
            {
                scenario.Entered.TrySetResult();
                // Deliberately ignore cancellation to verify that a late result cannot overwrite the store.
                await scenario.Release.Task;
                scenario.Returned.TrySetResult();
            }
            context.State.Total += context.Message.Value;
        }
    }

    public sealed class Scenario : TimeProvider, IAsyncDisposable
    {
        private readonly string _name;
        private const string Key = "one";
        private readonly ISagaStateStore _store;
        private readonly List<ServiceProvider> _providers = new();
        private readonly List<Exception?> _errors = new();
        private readonly Channel<Action> _heartbeats = Channel.CreateUnbounded<Action>();
        private readonly TaskCompletionSource<Action> _timeout = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Action> _leaseExpiry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _drain = Task.CompletedTask;
        private Task _capture = Task.CompletedTask;
        private string? _competingVersion;
        internal string? Mode;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(string Id, int Value)> Runs = new();
        internal ISagaContext<State, Open> Captured = null!;
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(1)) _heartbeats.Writer.TryWrite(() => callback(state));
            if (dueTime == TimeSpan.FromSeconds(2)) _leaseExpiry.TrySetResult(() => callback(state));
            if (dueTime == TimeSpan.FromSeconds(5)) _timeout.TrySetResult(() => callback(state));
            return TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        private SagaRecoveryOperations Worker => _providers[^1].GetRequiredService<SagaRecoveryOperations>();

        public Scenario(Guid id, ISagaStateStore? store = null)
        {
            _name = "orders-" + id.ToString("N");
            _store = store ?? new InMemorySagaStateStore(this);
        }

        private void Build(bool repair = false)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct =>
                {
                    direct.Publish<Open>();
                    direct.Publish<Wake>();
                    direct.Publish<PausedMessage>();
                });
                routes.UseSagas(options =>
                {
                    options.UseStore(_store);
                    options.DeadlinePolicy = new SagaDeadlinePolicy(2, TimeSpan.FromSeconds(10),
                        TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
                    if (repair) options.MapSavedEvent<Wake>("old.timer");
                    if (Mode == "conversion") options.MapSavedEvent<Wake>("old.timer", _ => throw new FormatException("private"));
                    options.Add<Workflow, State>().Named(_name)
                        .StartsWith<Open>(_ => Key)
                        .ContinuesWith<Wake>(_ => Key);
                });
            });
            _providers.Add(services.BuildServiceProvider(validateScopes: true));
        }

        public async Task GivenAnOrder()
        {
            Build();
            await _providers[^1].GetRequiredService<IEventRouter>().PublishAsync(new Open());
        }

        public async Task GivenTwoDeadlinesAndOneMissingMapping()
        {
            await GivenAnOrder();
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            var history = SagaHistory.Read(row);
            history.Deadlines![0].Contract = "old.timer";
            await _store.UpdateAsync(_name, Key, history.Record(row.State, null), row.Version);
            Now = Now.AddSeconds(2);
            Build();
        }

        public async Task WhenTheWorkerSweepsTwice()
        {
            await Worker.DrainAsync();
            await Worker.DrainAsync();
        }

        public async Task WhenAQuarantineHasLostItsAttemptCount()
        {
            await Worker.DrainAsync();
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            var history = SagaHistory.Read(row);
            var timer = history.Deadlines!.Single(d => d.QuarantineRevision is not null);
            timer.Attempts = 0;
            _competingVersion = await _store.UpdateAsync(_name, Key, history.Record(row.State, null), row.Version);
            _errors.Add(await Record.ExceptionAsync(() => Worker.ResumeDeadlineAsync(_name, Key, timer.InstanceId,
                timer.Name, timer.Generation, timer.QuarantineRevision!, "retry", "operator", "mapping restored")));
        }

        public async Task ThenResumeRejectsTheInvalidRecordWithoutWriting()
        {
            _errors.ShouldHaveSingleItem().ShouldBeOfType<JsonException>();
            (await _store.FindAsync(_name, Key)).ShouldNotBeNull().Version.ShouldBe(_competingVersion);
        }

        public async Task WhenAListenerObservesResume(string listenerMode)
        {
            await WhenTheWorkerSweepsTwice();
            var timer = (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem();
            Build(repair: true);
            var meter = _providers[^1].GetRequiredService<Route66Metrics>().Meter;
            using var listener = new MeterListener();
            var calls = 0;
            listener.InstrumentPublished = (instrument, source) =>
            {
                if (instrument.Meter == meter && instrument.Name == "route66.saga.recovery")
                    source.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            {
                calls++;
                if (listenerMode == "throwing") throw new IOException();
            });
            if (listenerMode != "disabled") listener.Start();
            await Worker.ResumeDeadlineAsync(_name, Key, timer.InstanceId, timer.Name, timer.Generation,
                timer.Revision!, "retry", "operator", "mapping restored");
            await WhenTheWorkerSweepsTwice();
            calls.ShouldBe(listenerMode == "disabled" ? 0 : 2);
        }

        public async Task ThenTheResumedTimerCommittedOnce()
        {
            Runs.Select(r => r.Value).ShouldBe(new[] { 2, 1 });
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(3);
            (await Worker.ListDeadlinesAsync(_name, Key)).ShouldBeEmpty();
            (await Worker.DeadlineAuditAsync(_name, Key)).ShouldHaveSingleItem();
        }

        public async Task WhenAnInvalidTimerIsRejected(string invalid)
        {
            var previous = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            var router = _providers[^1].GetRequiredService<IEventRouter>();
            Mode = invalid;
            if (invalid == "name")
                await Assert.ThrowsAsync<ArgumentException>(() => router.PublishAsync(new Wake(3)));
            else
            {
                using var identity = MessageScope.BeginSendingAs(new MessageMetadata("wake", " ", null));
                await Assert.ThrowsAsync<InvalidOperationException>(() => router.PublishAsync(new Wake(3)));
            }
            var current = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            current.Version.ShouldBe(previous.Version);
            SagaHistory.Read(current).Deadlines!.Count.ShouldBe(2);
        }

        public async Task ThenAValidDeliveryCanContinue()
        {
            Mode = null;
            await Worker.DrainAsync();
            Runs.ShouldHaveSingleItem().Value.ShouldBe(1);
            (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem().Name.ShouldBe("second");
        }

        public async Task WhenTheConverterFails()
        {
            Mode = "conversion";
            Build();
            await WhenTheWorkerSweepsTwice();
        }

        public async Task ThenOnlyTheSecondTimerRan(string reason)
        {
            Runs.ShouldHaveSingleItem().Value.ShouldBe(2);
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(2);
            var summary = (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem();
            summary.Name.ShouldBe("first");
            summary.Quarantined.ShouldBeTrue();
            summary.ReasonCode.ShouldBe(reason);
            var sample = (await ((IWorkProbe)Worker).ReadAsync(Now, default)).ShouldNotBeNull();
            sample.Due.ShouldBe(0);
            sample.Quarantined.ShouldBe(1);
            (await Worker.DrainAsync()).ShouldBe(0);
        }

        public async Task AndTwoWorkersResumeOnlyTheOriginalTimer()
        {
            var timer = (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem();
            Build(repair: true);
            var first = Worker;
            Build(repair: true);
            var second = Worker;
            Task<SagaDeadlineResume> Resume(SagaRecoveryOperations worker, string actor = "operator") =>
                worker.ResumeDeadlineAsync(_name, Key, timer.InstanceId, timer.Name, timer.Generation,
                    timer.Revision!, "retry", actor, "mapping restored");
            await Assert.ThrowsAsync<SagaConflictException>(() => first.ResumeDeadlineAsync(_name, Key,
                timer.InstanceId, timer.Name, "another-generation", timer.Revision!, "invalid", "operator", "stale"));
            var decisions = await Task.WhenAll(Resume(first), Resume(second));
            decisions[0].ShouldBeEquivalentTo(decisions[1]);
            decisions[0].PreviousAttempts.ShouldBe(1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(first, "different-operator"));
            await Task.WhenAll(first.DrainAsync(), second.DrainAsync());

            Runs.Select(r => r.Value).ShouldBe(new[] { 2, 1 });
            Runs[1].Id.ShouldBe(timer.MessageId);
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(3);
            (await first.ListDeadlinesAsync(_name, Key)).ShouldBeEmpty();
            (await Resume(second)).ShouldBeEquivalentTo(decisions[0]);
            (await first.DeadlineAuditAsync(_name, Key)).ShouldHaveSingleItem().ShouldBeEquivalentTo(decisions[0]);
            Now = Now.AddDays(8);
            await second.DrainAsync();
            (await first.DeadlineAuditAsync(_name, Key)).ShouldBeEmpty();
        }

        public async Task WhenTheHandlerUsesTheClosedContext()
        {
            _errors.Add(await Record.ExceptionAsync(() => Captured.PublishAsync(new Wake(3))));
            _errors.Add(await Record.ExceptionAsync(() => Captured.SendAsync(new Forward())));
            _errors.Add(Record.Exception(Captured.Finish));
            _errors.Add(Record.Exception(Captured.Cancel));
            _errors.Add(Record.Exception(() => Captured.CancelDeadline("first")));
            _errors.Add(Record.Exception(() => Captured.SetDeadline("third", Now, new Wake(4))));
            _errors.Add(await Record.ExceptionAsync(() => Captured.SchedulePublishAsync(new Wake(3), Now)));
            _errors.Add(await Record.ExceptionAsync(() => Captured.CancelScheduledSendAsync<Forward>("id")));
        }

        internal Task BeginBackgroundCapture()
        {
            _capture = Task.Run(() => Captured.PublishAsync(new PausedMessage(this)));
            return Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task WhenSerializationCompletesAfterClosure()
        {
            Release.SetResult();
            _errors.Add(await Record.ExceptionAsync(() => _capture));
        }

        public async Task ThenTheMessageWasRejected()
        {
            _errors.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            row.UnsentMessages.ShouldBeNull();
            (await Worker.ListDeadlinesAsync(_name, Key)).Count.ShouldBe(2);
        }

        public Task GivenABlockedContinuation(string mode) => GivenABlockedContinuation(mode, default);

        public async Task GivenABlockedContinuation(string mode, CancellationToken token)
        {
            Mode = mode;
            await GivenAnOrder();
            _drain = Worker.DrainAsync(token);
            await Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task WhenAnotherWorkerSeesTheSecondTimerBecomeDue()
        {
            Build();
            Now = Now.AddSeconds(1);
            var sample = (await ((IWorkProbe)Worker).ReadAsync(Now, default)).ShouldNotBeNull();
            var processed = await Worker.DrainAsync();
            Release.SetResult();
            await _drain.WaitAsync(TimeSpan.FromSeconds(5));
            processed.ShouldBe(0);
            sample.Leased.ShouldBe(1);
            sample.Due.ShouldBe(0);
        }

        public async Task ThenBothTimersCommitOnce()
        {
            (await Worker.DrainAsync()).ShouldBe(1);
            Runs.Select(run => run.Value).ShouldBe(new[] { 1, 2 });
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(3);
            (await Worker.ListDeadlinesAsync(_name, Key)).ShouldBeEmpty();
        }

        public async Task WhenTheClockAdvancesThroughTheCallback()
        {
            if (Mode == "replaced")
            {
                var current = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
                _competingVersion = await _store.UpdateAsync(_name, Key, current, current.Version);
            }
            for (var i = 0; i < 4; i++)
            {
                var heartbeat = await _heartbeats.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Now = Now.AddSeconds(1);
                heartbeat();
                if (Mode == "replaced") break;
                // The next heartbeat is armed only after the conditional write has completed.
                (await _heartbeats.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
            }
            if (Mode == "timeout")
            {
                Now = Now.AddSeconds(1);
                (await _timeout.Task.WaitAsync(TimeSpan.FromSeconds(5)))();
            }
            if (Mode != "renew") await _drain.WaitAsync(TimeSpan.FromSeconds(5));
            Release.SetResult();
            await Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await _drain.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task WhenRenewalIsCancelled(StalledRenewalStore store, CancellationTokenSource stop)
        {
            await StartRenewalAsync(store);
            stop.Cancel();
            _errors.Add(await Record.ExceptionAsync(() => _drain.WaitAsync(TimeSpan.FromSeconds(5))));
            store.Response.TrySetCanceled();
        }

        public async Task ThenTheWorkerReportsCancellation(CancellationToken token)
        {
            _errors.ShouldHaveSingleItem().ShouldBeOfType<OperationCanceledException>().CancellationToken.ShouldBe(token);
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(0);
        }

        private async Task StartRenewalAsync(StalledRenewalStore store)
        {
            var heartbeat = await _heartbeats.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Now = Now.AddSeconds(1);
            heartbeat();
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Release.SetResult();
            await Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task WhenRenewalStopsResponding(StalledRenewalStore store, bool executionTimeout)
        {
            await StartRenewalAsync(store);
            Now = Now.AddSeconds(executionTimeout ? 4 : 2);
            var timer = executionTimeout ? _timeout : _leaseExpiry;
            (await timer.Task.WaitAsync(TimeSpan.FromSeconds(5)))();
            await _drain.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task ThenAnotherDeadlineProceeds(StalledRenewalStore store)
        {
            store.Response.Task.IsCompleted.ShouldBeFalse();
            (await Worker.DrainAsync()).ShouldBe(1);
            store.Response.SetException(new IOException("Late acknowledgement failure"));
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(2);
            var first = (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem();
            first.Name.ShouldBe("first");
            first.Attempts.ShouldBe(1);
        }

        public async Task ThenOnlyAValidLeaseCommitted()
        {
            Runs.ShouldHaveSingleItem().Value.ShouldBe(1);
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(Mode == "renew" ? 1 : 0);
            if (Mode == "replaced") row.Version.ShouldBe(_competingVersion);
            if (Mode == "timeout")
            {
                var first = (await Worker.ListDeadlinesAsync(_name, Key)).First();
                first.ReasonCode.ShouldBe("timeout");
                first.RetryAt.ShouldBe(Now.AddSeconds(10));
            }
        }

        public async Task GivenAFailingTimer()
        {
            Mode = "failure";
            await GivenAnOrder();
            await Worker.DrainAsync();
            var first = (await Worker.ListDeadlinesAsync(_name, Key, pageSize: 1)).ShouldHaveSingleItem();
            first.Name.ShouldBe("first");
            first.RetryAt.ShouldBe(Now.AddSeconds(10));
            first.Attempts.ShouldBe(1);
            (await Worker.ListDeadlinesAsync(_name, Key, first.Name)).ShouldHaveSingleItem().Name.ShouldBe("second");
            (await Worker.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenTheRetryBecomesDue(bool expire)
        {
            Build();
            Now = Now.AddSeconds(expire ? 70 : 10);
            await WhenTheWorkerSweepsTwice();
        }

        public async Task ThenTheFailedTimerAloneIsQuarantined(bool expire)
        {
            var row = (await _store.FindAsync(_name, Key)).ShouldNotBeNull();
            JsonSerializer.Deserialize<State>(row.State!)!.Total.ShouldBe(2);
            var first = (await Worker.ListDeadlinesAsync(_name, Key)).ShouldHaveSingleItem();
            first.Quarantined.ShouldBeTrue();
            first.ReasonCode.ShouldBe(expire ? "age_limit" : "handler");
            first.Attempts.ShouldBe(expire ? 1 : 2);
            Runs.Count(r => r.Value == 1).ShouldBe(first.Attempts);
            Runs.Where(r => r.Value == 1).Select(r => r.Id).Distinct().ShouldHaveSingleItem();
        }

        public void ThenEveryLateOperationFailed()
        {
            foreach (var error in _errors)
                error.ShouldBeOfType<InvalidOperationException>();
            Runs.ShouldBeEmpty();
        }

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            foreach (var provider in _providers) await provider.DisposeAsync();
        }
    }
}
