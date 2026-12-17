using System.Diagnostics.Metrics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class CleanupTests
{
    [Theory]
    [InlineData("Cleanup:PageSize", "0", typeof(ArgumentOutOfRangeException))]
    [InlineData("Cleanup:MaxPages", "1001", typeof(ArgumentOutOfRangeException))]
    [InlineData("Cleanup:TimeBudget", "00:00:00", typeof(ArgumentOutOfRangeException))]
    [InlineData("Cleanup:JitterFraction", "1.5", typeof(ArgumentOutOfRangeException))]
    [InlineData("Cleanup:FailureBackoff", "00:00:00", typeof(ArgumentOutOfRangeException))]
    [InlineData("Cleanup:Unknown", "42", typeof(InvalidOperationException))]
    [InlineData("Cleanup", "true", typeof(InvalidOperationException))]
    public void InvalidConfigurationCannotEnableUnboundedMaintenance(string key, string value, Type error)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        Record.Exception(() => CleanupOptions.Read(config)?.Snapshot()).ShouldBeOfType(error);
    }

    [Theory, AutoData]
    public void ExpiredReceiptsShrinkAcrossWindows(ReceiptFixture fixture, Guid owner)
    {
        this.Given(_ => fixture.GivenExpiredAndPendingReceipts(owner))
            .When(_ => fixture.WhenFiftyMoreExpireEachSecond())
            .Then(_ => fixture.ThenBacklogShrinksEverySecond())
            .And(_ => fixture.AndFreshAndForeignWorkSurvives())
            .BDDfy();
    }

    [Theory, AutoData]
    public async Task ManualOperationsSurviveFaultyPurgeObservers(Guid id)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:" + id);
            routes.UseInbox(o => o.UseInMemoryStore());
            routes.UseOutbox(o =>
            {
                o.ProducerOnly = true;
                o.UseInMemoryStore();
            });
        });
        await using var provider = services.BuildServiceProvider();
        var instrument = provider.GetRequiredService<Route66Metrics>().PurgeDuration;
        using var listener = new MeterListener();
        listener.EnableMeasurementEvents(instrument);
        var observed = new List<string>();
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            observed.Add((string)tags[0].Value!);
            throw new InvalidOperationException("Faulty meter listener");
        });
        listener.Start();
        (await provider.GetRequiredService<InboxMaintenance>().PurgeAsync()).ShouldBe(0);
        (await provider.GetRequiredService<OutboxDispatcher>().DrainAsync()).ShouldBe(0);
        observed.ShouldBe(new[] { "inbox", "outbox" });
    }

    [Theory, AutoData]
    public async Task ManualPurgeRetainsItsLimitAndWorkerUsesTheSnapshot(Guid id)
    {
        var clock = new FakeTimeProvider();
        var source = new Uri("urn:" + id);
        var store = new InMemoryInboxStore(clock);
        var services = new ServiceCollection();
        var settings = new CleanupOptions { PageSize = 3, MaxPages = 2, JitterFraction = 0 };
        services.AddSingleton<TimeProvider>(clock);
        services.AddRoute66(routes =>
        {
            routes.Source = source;
            routes.UseInbox(o =>
            {
                o.BatchSize = 2;
                o.Cleanup = settings;
                o.UseStore(store);
            });
        });
        settings.PageSize = 99;
        await using var provider = services.BuildServiceProvider();
        var owner = DeliveryIdentity.ConsumerKey(source.OriginalString);
        for (var i = 0; i < 9; i++)
        {
            await using var tx = await store.BeginAsync(owner, i.ToString(), default);
            await tx!.CommitAsync(default);
        }
        clock.Advance(TimeSpan.FromDays(8));
        var maintenance = provider.GetRequiredService<InboxMaintenance>();
        (await maintenance.PurgeAsync()).ShouldBe(2);
        var worker = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "InboxCleanupService");
        var probe = provider.GetServices<IWorkerProbe>().Single(p => p.Kind == "inbox");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(timeout.Token);
        while (!probe.Read().LastSuccess.HasValue) await Task.Delay(1, timeout.Token);
        await worker.StopAsync(timeout.Token);
        probe.Read().Purged.ShouldBe(8);
        (await maintenance.PurgeAsync()).ShouldBe(1);
    }

    [Theory, AutoData]
    public async Task SlowCleanupCannotBlockDispatchOrClearANewerFailure(Guid id)
    {
        var store = new BlockedStore();
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:" + id);
            routes.UseOutbox(o =>
            {
                o.UseStore(store);
                o.PollInterval = TimeSpan.FromMilliseconds(10);
                o.Cleanup = new CleanupOptions { JitterFraction = 0, TimeBudget = TimeSpan.FromSeconds(30) };
            });
        });
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "OutboxWorker");
        var probe = provider.GetServices<IWorkerProbe>().Single(p => p.Kind == "outbox");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(timeout.Token);
        try
        {
            await store.Started.Task.WaitAsync(timeout.Token);
            while (!probe.Read().FailedSince.HasValue) await Task.Delay(1, timeout.Token);
        }
        finally
        {
            store.Release.TrySetResult();
            await worker.StopAsync(timeout.Token);
        }
        probe.Read().LastSuccess.ShouldBeNull();
        probe.Read().FailedSince.ShouldNotBeNull();
        store.Pages.ShouldBe(1);
    }

    [Theory, AutoData]
    public async Task BudgetStopsNewPagesAndOnlyStoreFailuresBackOff(Guid id)
    {
        var clock = new FakeTimeProvider();
        var options = new CleanupOptions { PageSize = 2, MaxPages = 3, JitterFraction = 0 };
        var sweep = new CleanupSweep(options, clock);
        var calls = 0;
        var interval = TimeSpan.FromSeconds(1);
        await sweep.RunAsync((size, token) =>
        {
            if (++calls > 1)
            {
                clock.Advance(options.TimeBudget);
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(size);
        }, interval, default);
        calls.ShouldBe(2);
        sweep.BackingOff.ShouldBeFalse();
        await Should.ThrowAsync<TimeoutException>(() => sweep.RunAsync((_, _) => throw new TimeoutException(id.ToString()), interval, default));
        sweep.BackingOff.ShouldBeTrue();
        await sweep.RunAsync((_, _) => throw new InvalidOperationException(), interval, default);
        clock.Advance(options.FailureBackoff);
        await sweep.RunAsync((size, _) => { calls++; return Task.FromResult(size); }, interval, default, busy: true);
        calls.ShouldBe(3);
        await sweep.RunAsync((_, _) => { calls++; return Task.FromResult(1); }, interval, default);
        calls.ShouldBe(4);
        await Should.ThrowAsync<OperationCanceledException>(() => sweep.RunAsync((_, _) => throw new InvalidOperationException(),
            interval, new CancellationToken(true)));
    }

    public sealed class ReceiptFixture
    {
        private readonly FakeTimeProvider _clock = new();
        private readonly List<long?> _remaining = new();
        private readonly TimeSpan _retention = TimeSpan.FromSeconds(1);
        private InMemoryOutboxStore _store = null!;
        private string _owner = null!;

        public async Task GivenExpiredAndPendingReceipts(Guid id)
        {
            _owner = id.ToString();
            _store = new InMemoryOutboxStore(_clock);
            for (var i = 0; i < 200; i++) await Commit(_owner, "old" + i);
            await Commit("foreign", "other");
            await Commit(_owner, "pending", "pending-payload");
        }

        public async Task WhenFiftyMoreExpireEachSecond()
        {
            var sweep = new CleanupSweep(new CleanupOptions { PageSize = 25, MaxPages = 4, JitterFraction = 0 }, _clock);
            for (var second = 0; second < 4; second++)
            {
                for (var i = 0; i < 50; i++) await Commit(_owner, second + "-" + i);
                _clock.Advance(_retention);
                await sweep.RunAsync((size, token) => _store.PurgeAsync(_owner, _retention, size, token), _retention, default);
                _remaining.Add((await _store.ReadWorkAsync(_owner, _retention, default)).Expired);
            }
        }

        public void ThenBacklogShrinksEverySecond() => _remaining.ShouldBe(new long?[] { 150, 100, 50, 0 });

        public async Task AndFreshAndForeignWorkSurvives()
        {
            await Commit(_owner, "old0");
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                _store.PurgeAsync(_owner, _retention, 50, default))));
            results.Sum().ShouldBe(0);
            (await _store.IsCommittedAsync(_owner, "old0", default)).ShouldBeTrue();
            (await _store.IsCommittedAsync("foreign", "other", default)).ShouldBeTrue();
            (await _store.ClaimAsync(_owner, "pending", _retention, default)).ShouldNotBeNull();
        }

        private async Task Commit(string owner, string id, string? payload = null)
        {
            await using var tx = await _store.BeginAsync(owner, id, default);
            await tx!.CommitAsync(payload, null, Array.Empty<OutboxSchedule>(), default);
        }
    }

    private sealed class BlockedStore : IOutboxStore
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pages { get; private set; }
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
            => Started.Task.IsCompleted ? throw new TimeoutException() : Task.FromResult<OutboxBatch?>(null);

        public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
        {
            Pages++;
            Started.TrySetResult();
            await Release.Task;
            return 0;
        }

        public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token) => throw new NotSupportedException();
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) => throw new NotSupportedException();
    }
}
