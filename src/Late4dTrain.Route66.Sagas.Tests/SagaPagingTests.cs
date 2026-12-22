using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public sealed class SagaPagingTests
{
    [Theory]
    [InlineAutoData(SagaPageKind.Pending)]
    [InlineAutoData(SagaPageKind.Maintenance)]
    public async Task InMemoryScanStopsAtThePhysicalPageEvenWhenNothingIsEligible(SagaPageKind kind, string name)
    {
        var store = new InMemorySagaStateStore();
        var query = (ISagaPageQuery)store;
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(10);
        var parked = new SagaRecord("{}", null, "{}", DateTimeOffset.MaxValue);
        var version = await store.InsertAsync(name, "first", parked);
        await store.InsertAsync(name, "second", parked);
        var eligible = kind == SagaPageKind.Pending
            ? new SagaRecord("{}", "[]", "{}")
            : new SagaRecord("{}", null, "{}", cutoff);
        await store.InsertAsync(name, "third", eligible);

        var first = await query.ReadPageAsync(name, kind, cutoff, null, null, 1);
        first.Items.ShouldBeEmpty();
        first.HasMore.ShouldBeTrue();
        await store.DeleteAsync(name, "first", version);
        var second = await query.ReadPageAsync(name, kind, cutoff, null, first.Continuation, 1);
        second.Items.ShouldBeEmpty();
        second.HasMore.ShouldBeTrue();
        var last = await query.ReadPageAsync(name, kind, cutoff, null, second.Continuation, 1);
        last.Items.ShouldHaveSingleItem().Key.ShouldBe("third");
        var end = await query.ReadPageAsync(name, kind, cutoff, "third", null, 1);
        end.Items.ShouldBeEmpty();
        end.HasMore.ShouldBeFalse();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task BoundedSweepsRotateNamesAndPassEveryBlockedPrefix(bool restart, Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenASparseBacklog())
            .When(_ => scenario.WhenSweepingWithSmallBudgets(restart))
            .Then(_ => scenario.ThenOnlyEligibleMessagesWereDelivered())
            .And(_ => scenario.AndBlockedRecordsDidNotChange())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task InspectionCanCrossEmptyPhysicalPagesWithoutRevealingAnotherOwnersKeys(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenForeignRecordsAndPendingTimers())
            .When(_ => scenario.WhenListingOneVisibleSendAtATime())
            .Then(_ => scenario.ThenContinuationsCannotCrossScopes())
            .And(_ => scenario.AndTimerListingIsIndependentOfTheSendQueue())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AReplacementAfterThePageWasReadMustWaitForItsOwnCutoff(Guid id)
    {
        await using var scenario = new Scenario(id);
        await scenario.WhenThePageChangesBeforeLoading();
    }

    [Theory]
    [AutoData]
    public async Task AStoreThatBlocksBeforeReturningATaskCannotHoldTheReader(Guid id)
    {
        await using var scenario = new Scenario(id);
        await scenario.WhenTheStoreBlocksSynchronously();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task CancellationOrTimeoutReleasesTheCallerEvenIfAStoreDoesNotCooperate(bool cancel, Guid id)
    {
        await using var scenario = new Scenario(id);
        await scenario.WhenTheStoreStalls(cancel);
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(101, 1, 1, 1)]
    [InlineData(5, 0, 1, 1)]
    [InlineData(1, 101, 1, 1)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(1, 1, 10001, 1)]
    [InlineData(1, 1, 1, 0)]
    public void InvalidReadLimitsFailBeforeDispatch(int size, int pages, int records, int milliseconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SagaReadLimits(size, pages, records,
            TimeSpan.FromMilliseconds(milliseconds)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitReadLimitsRequireAKeysetStore(bool configure)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseSagas(options =>
        {
            options.UseStore(new SagaFixture.RacingSagaStateStore(new InMemorySagaStateStore(), SagaFixture.RacingSagaStateStore.Race.Insert));
            if (configure) options.ReadLimits = new SagaReadLimits(maxRecords: 1);
        }));
        await using var provider = services.BuildServiceProvider();
        if (configure)
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<SagaSettings>())
                .Message.ShouldContain(nameof(ISagaPageQuery));
        else provider.GetRequiredService<SagaSettings>().ShouldNotBeNull();
    }

    [Theory]
    [AutoData]
    public async Task ASlowKeyCannotDelayTheNextKeyForever(Guid id)
    {
        await using var scenario = new Scenario(id);
        await scenario.WhenARecordExhaustsTheRemainingBudget();
    }

    public sealed record Notice : IEvent;

    private sealed class Scenario : TimeProvider, IEventHandler<Notice>, IAsyncDisposable
    {
        // Real time only bounds a stuck test. The fake clock controls the reader's deadline.
        private static readonly TimeSpan TestGuard = TimeSpan.FromSeconds(15);
        private readonly RecordingStore _store;
        private readonly ServiceProvider _provider;
        private readonly SagaSettings _settings;
        private SagaUnsentMessageResender _worker = null!;
        private SagaRecoveryOperations _inspection = null!;
        private readonly List<string> _sent = new();
        private readonly List<string> _listed = new();
        private readonly Dictionary<string, string> _versions = new();
        private string? _foreignCursor;
        private readonly string _source;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private readonly TaskCompletionSource<Action> _timer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer.TrySetResult(() => { _now += dueTime; callback(state); });
            return TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public Scenario(Guid id)
        {
            _source = "urn:orders:" + id;
            _store = new RecordingStore(new InMemorySagaStateStore(this));
            _settings = new SagaSettings(10, _source, ["orders", "refunds"], this,
                readLimits: new SagaReadLimits(pageSize: 2, maxPages: 2, maxRecords: 3, timeout: TimeSpan.FromSeconds(5)));
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddRoute66(routes => routes.UseDirect(direct => direct.Publish<Notice>()));
            _provider = services.BuildServiceProvider();
            Restart();
        }

        private void Restart()
        {
            _worker = new SagaUnsentMessageResender(_store, _provider.GetRequiredService<IRoute66Router>(), this,
                NullLogger.Instance, TimeSpan.FromSeconds(10), _settings);
            _inspection = new SagaRecoveryOperations(_store, _settings, _worker, [], NullLogger.Instance);
        }

        private SagaRecord Pending(string id, string? owner = null, bool blocked = false, bool timers = false)
        {
            var history = new SagaHistory { InstanceId = "instance", Owner = owner ?? _source, MessageIds = ["sent"] };
            if (blocked) history.Failure = new SagaSendFailure { Version = 1, Attempts = 1, MessageId = id };
            if (timers)
            {
                history.Deadlines = new();
                foreach (var name in new[] { "pay", "check", "remind" })
                {
                    var timer = new SagaDeadline
                    {
                        InstanceId = history.InstanceId,
                        Name = name,
                        Generation = "1",
                        Contract = "notice",
                        Message = JsonSerializer.SerializeToElement(new Notice()),
                        MessageId = name,
                        CorrelationId = id,
                        CausationId = "parent",
                        DueAt = _now
                    };
                    if (name != "pay")
                    {
                        timer.Attempts = 1;
                        timer.ReasonCode = "mapping";
                        timer.FirstFailure = _now;
                        timer.QuarantineRevision = Guid.NewGuid().ToString("N");
                    }
                    history.Deadlines.Add(timer);
                }
            }
            var message = UnsentMessages.Event(new Notice(), new MessageMetadata(id, "group", "start"), "receipt");
            return history.Record("{}", UnsentMessages.Append(null, [message]));
        }

        public async Task GivenASparseBacklog()
        {
            for (var i = 0; i < 20; i++)
            {
                var key = $"hidden-{i:D3}";
                var row = (i % 3) switch
                {
                    0 => Pending(key, "foreign"),
                    1 => Pending(key, blocked: true),
                    _ => new SagaRecord("{}", "[]", "{}")
                };
                _versions[key] = await _store.InsertAsync("orders", key, row);
            }
            await _store.InsertAsync("orders", "z", Pending("later"));
            await _store.InsertAsync("refunds", "a", Pending("other-name"));
            _now = _now.AddMinutes(1);
        }

        public async Task WhenSweepingWithSmallBudgets(bool restart)
        {
            for (var i = 0; i < 25 && _sent.Count < 2; i++)
            {
                _store.ResetCounters();
                if (i == 2 && restart) Restart();
                await _worker.ResendAsync();
                if (i == 0) _sent.ShouldBe(["other-name"]);
                _store.CheckBudget();
                _now = _now.AddMinutes(1);
            }
            var cutoffs = _store.OrdersCutoffs.Distinct().Count();
            cutoffs.ShouldBe(restart ? 2 : 1);
        }

        public void ThenOnlyEligibleMessagesWereDelivered() => _sent.ShouldBe(["other-name", "later"]);

        public async Task AndBlockedRecordsDidNotChange()
        {
            foreach (var row in _versions)
                (await _store.FindAsync("orders", row.Key)).ShouldNotBeNull().Version.ShouldBe(row.Value);
        }

        public async Task GivenForeignRecordsAndPendingTimers()
        {
            for (var i = 0; i < 8; i++)
                await _store.InsertAsync("orders", "hidden-" + i, Pending("foreign", "other", timers: true));
            await _store.InsertAsync("orders", "valid", Pending("valid", timers: true));
            _store.EmitEmptyPages = true;
        }

        public async Task WhenListingOneVisibleSendAtATime()
        {
            string? cursor = null;
            for (var i = 0; i < 20; i++)
            {
                _store.ResetCounters();
                var page = await _inspection.ListAsync("orders", cursor, pageSize: 1);
                _store.CheckBudget();
                _listed.AddRange(page.Items.Select(item => item.SagaKey));
                cursor = page.AfterKey;
                if (cursor is null) break;
                cursor.ShouldNotContain("hidden");
                _foreignCursor ??= cursor;
            }
            cursor.ShouldBeNull();
            _listed.ShouldBe(["valid"]);
        }

        public async Task ThenContinuationsCannotCrossScopes()
        {
            _foreignCursor.ShouldNotBeNull();
            await Assert.ThrowsAsync<ArgumentException>(() => _inspection.ListAsync("refunds", _foreignCursor));
            await Assert.ThrowsAsync<ArgumentException>(() => _inspection.ListDeadlinePageAsync("orders", _foreignCursor));
            await Assert.ThrowsAsync<ArgumentException>(() => _inspection.ListAsync("orders", "hidden-1"));
            Restart();
            await Assert.ThrowsAsync<ArgumentException>(() => _inspection.ListAsync("orders", _foreignCursor));
        }

        public async Task AndTimerListingIsIndependentOfTheSendQueue()
        {
            var timers = new List<string>();
            string? cursor = null;
            for (var i = 0; i < 20; i++)
            {
                _store.ResetCounters();
                var page = await _inspection.ListDeadlinePageAsync("orders", cursor, 1, quarantinedOnly: true);
                _store.CheckBudget();
                foreach (var item in page.Items)
                {
                    item.SagaKey.ShouldBe("valid");
                    item.Quarantined.ShouldBeTrue();
                    timers.Add(item.Name);
                }
                cursor = page.AfterKey;
                if (cursor is null) break;
            }
            cursor.ShouldBeNull();
            timers.ShouldBe(["check", "remind"]);
            (await _inspection.ListDeadlinesAsync("orders", "valid")).Count.ShouldBe(3);
        }

        public async Task WhenThePageChangesBeforeLoading()
        {
            await _store.InsertAsync("orders", "a", Pending("old"));
            _now = _now.AddMinutes(1);
            _store.Replace = async () =>
            {
                var version = (await _store.FindAsync("orders", "a")).ShouldNotBeNull().Version;
                await _store.UpdateAsync("orders", "a", Pending("new"), version);
            };
            (await _worker.ResendAsync()).ShouldBe(0);
            _sent.ShouldBeEmpty();
            _now = _now.AddMinutes(1);
            (await _worker.ResendAsync()).ShouldBe(1);
            _sent.ShouldBe(["new"]);
        }

        public async Task WhenARecordExhaustsTheRemainingBudget()
        {
            await _store.InsertAsync("orders", "a", Pending("slow"));
            await _store.InsertAsync("orders", "b", Pending("next"));
            _now = _now.AddMinutes(1);
            _store.OnLoad = () => _now = _now.AddSeconds(5);
            var start = GetTimestamp();
            await Assert.ThrowsAsync<TimeoutException>(() => _worker.ResendAsync());
            GetElapsedTime(start).ShouldBe(_settings.ReadLimits.Timeout);
            _store.CheckBudget();
            _sent.ShouldBeEmpty();
            _store.OnLoad = null;
            (await _worker.ResendAsync()).ShouldBe(1);
            _sent.ShouldBe(["next"]);
            (await _worker.ResendAsync()).ShouldBe(1);
            _sent.ShouldBe(["next", "slow"]);
        }

        public async Task WhenTheStoreStalls(bool cancel)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _store.BeforePage = () => entered.TrySetResult();
            _store.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource();
            var blocked = _inspection.ListAsync("orders", token: stop.Token);
            try
            {
                await entered.Task.WaitAsync(TestGuard);
                var fire = await _timer.Task.WaitAsync(TestGuard);
                blocked.IsCompleted.ShouldBeFalse();
                if (cancel)
                {
                    stop.Cancel();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => blocked).WaitAsync(TestGuard);
                }
                else
                {
                    fire();
                    await Assert.ThrowsAsync<TimeoutException>(() => blocked).WaitAsync(TestGuard);
                }
            }
            finally
            {
                _store.Stall.SetException(new IOException());
            }
        }

        public async Task WhenTheStoreBlocksSynchronously()
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _store.BeforePage = () =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromMinutes(1));
                finished.TrySetResult();
            };
            var start = GetTimestamp();
            var listing = _inspection.ListAsync("orders");
            try
            {
                await entered.Task.WaitAsync(TestGuard);
                var fire = await _timer.Task.WaitAsync(TestGuard);
                listing.IsCompleted.ShouldBeFalse();
                fire();
                await Assert.ThrowsAsync<TimeoutException>(() => listing).WaitAsync(TestGuard);
                GetElapsedTime(start).ShouldBe(_settings.ReadLimits.Timeout);
                finished.Task.IsCompleted.ShouldBeFalse();
            }
            finally
            {
                release.Set();
                await finished.Task.WaitAsync(TestGuard);
                await Record.ExceptionAsync(() => listing).WaitAsync(TestGuard);
            }
        }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            _sent.Add(context.MessageId);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    private sealed class RecordingStore(InMemorySagaStateStore inner) : ISagaPageQuery, ISagaStateStore
    {
        private int _pages, _loaded, _visited, _peak;
        public bool EmitEmptyPages;
        public Action? BeforePage;
        public Action? OnLoad;
        public Func<Task>? Replace;
        public TaskCompletionSource<SagaKeyPage>? Stall;
        public List<DateTimeOffset> OrdersCutoffs { get; } = new();

        public void ResetCounters() => _pages = _loaded = _visited = _peak = 0;
        public void CheckBudget()
        {
            _pages.ShouldBeLessThanOrEqualTo(2);
            _loaded.ShouldBeLessThanOrEqualTo(3);
            _visited.ShouldBeLessThanOrEqualTo(3);
            _peak.ShouldBeLessThanOrEqualTo(2);
        }

        public async Task<SagaKeyPage> ReadPageAsync(string name, SagaPageKind kind, DateTimeOffset cutoff, string? afterKey,
            string? continuation, int limit, CancellationToken token)
        {
            BeforePage?.Invoke();
            _pages++;
            if (name == "orders") OrdersCutoffs.Add(cutoff);
            if (Stall is not null) return await Stall.Task;
            if (EmitEmptyPages && continuation is null) return new SagaKeyPage([], true, "physical");
            var page = await ((ISagaPageQuery)inner).ReadPageAsync(name, kind, cutoff, afterKey,
                EmitEmptyPages && continuation == "physical" ? null : continuation, limit, token);
            _visited += page.Items.Count;
            _peak = Math.Max(_peak, page.Items.Count);
            if (Replace is { } change && page.Items.Count > 0)
            {
                Replace = null;
                await change();
            }
            return page;
        }

        public Task<StoredSagaState?> FindAsync(string name, string key, CancellationToken token = default)
        {
            _loaded++;
            OnLoad?.Invoke();
            return inner.FindAsync(name, key, token);
        }
        public Task<string> InsertAsync(string name, string key, SagaRecord value, CancellationToken token = default) =>
            inner.InsertAsync(name, key, value, token);
        public Task<string> UpdateAsync(string name, string key, SagaRecord value, string version, CancellationToken token = default) =>
            inner.UpdateAsync(name, key, value, version, token);
        public Task DeleteAsync(string name, string key, string version, CancellationToken token) =>
            inner.DeleteAsync(name, key, version, token);
        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset before, int count,
            CancellationToken token) => throw new NotSupportedException();
    }
}
