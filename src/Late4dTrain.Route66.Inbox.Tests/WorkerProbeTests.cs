using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class WorkerProbeTests
{
    [Theory]
    [AutoData]
    public async Task ObservingExpiredReceiptsNeitherPurgesNorRenewsThem(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAnExpiredReceiptAndAForeignReceipt())
            .When(_ => scenario.WhenBothReplicasInspectTheOwner())
            .Then(_ => scenario.ThenOnlyCleanupCanRemoveTheReceipt())
            .And(_ => scenario.AndOnlyTheReplicaDoingTheWorkRecordsProgress())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(1)]
    [InlineAutoData(10)]
    public void ConsecutiveFailuresKeepTheOriginalGraceBoundary(int count, DateTimeOffset at)
    {
        var worker = new WorkerProbe("drain", TimeSpan.FromSeconds(5));
        worker.Succeeded(at);
        var empty = worker.Read();
        for (var index = 1; index <= count; index++)
        {
            worker.Attempt();
            worker.LeaseLost();
            worker.Failed(at.AddSeconds(index));
        }
        empty.Attempts.ShouldBe(0);
        empty.LastProgress.ShouldBeNull();
        var unavailable = worker.Read();
        unavailable.FailedSince.ShouldBe(at.AddSeconds(1));
        unavailable.LastFailure.ShouldBe(at.AddSeconds(count));
        unavailable.LastSuccess.ShouldBe(at);
        unavailable.LeaseLosses.ShouldBe(count);
        worker.Succeeded(at.AddMinutes(1));
        worker.Read().FailedSince.ShouldBeNull();
    }

    private sealed class Scenario(Guid id) : TimeProvider, IAsyncDisposable
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UnixEpoch;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private ServiceProvider _first = null!;
        private ServiceProvider _second = null!;
        private readonly List<WorkSample> _samples = new();
        private readonly string _owner = DeliveryIdentity.ConsumerKey("urn:shop");
        public override DateTimeOffset GetUtcNow() => _now;

        public async Task GivenAnExpiredReceiptAndAForeignReceipt()
        {
            var store = new InMemoryInboxStore(this);
            foreach (var owner in new[] { _owner, "foreign" })
            {
                await using var receipt = (await store.BeginAsync(owner, id.ToString(), default)).ShouldNotBeNull();
                await receipt.CommitAsync(default);
            }
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:shop");
                routes.UseInbox(options =>
                {
                    options.Retention = TimeSpan.FromSeconds(10);
                    options.UseStore(store);
                });
            });
            _first = services.BuildServiceProvider();
            _second = services.BuildServiceProvider();
            _now = _start.AddSeconds(40);
        }

        public async Task WhenBothReplicasInspectTheOwner()
        {
            foreach (var provider in new[] { _first, _second })
            {
                var probe = provider.GetRequiredService<IWorkProbe>();
                _samples.Add((await probe.ReadAsync(_now, default)).ShouldNotBeNull());
                await Assert.ThrowsAsync<OperationCanceledException>(() => probe.ReadAsync(_now, new CancellationToken(true)));
            }
        }

        public async Task ThenOnlyCleanupCanRemoveTheReceipt()
        {
            foreach (var sample in _samples)
            {
                sample.Expired.ShouldBe(1);
                sample.OldestExpired.ShouldBe(_start.AddSeconds(10));
            }
            (await _second.GetRequiredService<InboxMaintenance>().PurgeAsync()).ShouldBe(1);
            var next = await _first.GetRequiredService<IWorkProbe>().ReadAsync(_now, default);
            next.ShouldNotBeNull().Expired.ShouldBe(0);
        }

        public void AndOnlyTheReplicaDoingTheWorkRecordsProgress()
        {
            _first.GetRequiredService<IWorkerProbe>().Read().Purged.ShouldBe(0);
            var worker = _second.GetRequiredService<IWorkerProbe>().Read();
            worker.Purged.ShouldBe(1);
            worker.LastProgress.ShouldBe(_now);
        }

        public async ValueTask DisposeAsync()
        {
            if (_first is not null) await _first.DisposeAsync();
            if (_second is not null) await _second.DisposeAsync();
        }
    }
}
