using AutoFixture.Xunit2;
using Late4dTrain.Route66.Receiving;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class InMemoryOutboxStoreTests
{
    private readonly ManualClock _clock = new();

    [Theory]
    [AutoData]
    public void Lookup_SeesCommittedBatchesWithoutClaimingThemOrRefreshingRetention(StoreFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEmptyStore())
            .When(_ => fixture.WhenABatchIsCommitted())
            .Then(_ => fixture.ThenLookupTracksTheReceiptWithoutClaimingOrRetainingIt())
            .BDDfy();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConcurrentReservation_WaitsUntilTheFirstAttemptCommitsOrRollsBack(bool commit)
    {
        var store = new InMemoryOutboxStore(_clock);
        Task<IOutboxTransaction?> competing;
        await using (var first = await store.BeginAsync("orders", "same", default))
        {
            competing = store.BeginAsync("orders", "same", default);
            competing.IsCompleted.ShouldBeFalse();
            if (commit)
            {
                await first!.CommitAsync(null, null, [], default);
            }
        }

        await using var second = await competing.WaitAsync(TimeSpan.FromSeconds(5));
        if (commit)
        {
            second.ShouldBeNull();
        }
        else
        {
            second.ShouldNotBeNull();
            await second!.CommitAsync("batch", null, [], default);
            (await store.ClaimAsync("orders", "same", TimeSpan.FromMinutes(1), default))!.Payload.ShouldBe("batch");
        }
    }

    [Theory]
    [AutoData]
    public async Task CancellingAWaitingReservation_LeavesTheOriginalTransactionInControl(StoreFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOpenReservation())
                .When(_ => fixture.WhenACompetingReservationIsCancelled())
                .Then(_ => fixture.ThenOnlyTheOriginalReservationCanCommit())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public void ExpiredLease_AllowsAReplacementToResumeAtTheSavedPosition(StoreFixture fixture)
    {
        this.Given(_ => fixture.GivenAPartlyDispatchedBatch())
            .When(_ => fixture.WhenTheLeaseExpires())
            .Then(_ => fixture.ThenTheReplacementResumesAndFencesThePreviousWorker())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ADeferredBatch_IsEligibleOnlyForItsOwnerOnceTheRetryDelayHasElapsed(StoreFixture fixture)
    {
        this.Given(_ => fixture.GivenADeferredBatch())
            .When(_ => fixture.WhenTheRetryDelayElapses())
            .Then(_ => fixture.ThenOnlyTheMatchingOwnerAndIdCanClaimTheBatch())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Purge_RespectsOwnerAgeAndPageSizeAndKeepsUndeliveredMessages(StoreFixture fixture)
    {
        this.Given(_ => fixture.GivenOldRecentAndPendingReceiptsAcrossOwners())
            .When(_ => fixture.WhenPurgingOneOwnerInPages())
            .Then(_ => fixture.ThenRecentForeignAndUndeliveredReceiptsRemain())
            .BDDfy();
    }

    public sealed class StoreFixture : IAsyncDisposable
    {
        private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
        private readonly ManualClock _clock = new();
        private readonly InMemoryOutboxStore _store;
        private IOutboxReceiptLookup Lookup => _store;
        private IOutboxTransaction? _reservation;
        private OutboxBatch _first = null!;
        private OutboxBatch _replacement = null!;
        private Exception? _failure;
        private readonly List<int> _purged = new();

        public StoreFixture() => _store = new InMemoryOutboxStore(_clock);

        public async Task GivenAnEmptyStore() =>
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();

        public async Task WhenABatchIsCommitted()
        {
            await using var transaction = await _store.BeginAsync("orders", "one", default);
            transaction.ShouldNotBeNull();
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();
            await transaction.CommitAsync("batch", null, [], default);
        }

        public async Task ThenLookupTracksTheReceiptWithoutClaimingOrRetainingIt()
        {
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await Lookup.IsCommittedAsync("other", "one", default)).ShouldBeFalse();
            (await Lookup.IsCommittedAsync("orders", "other", default)).ShouldBeFalse();
            var batch = await _store.ClaimAsync("orders", "one", Lease, default);
            batch.ShouldNotBeNull();
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await _store.AdvanceAsync(batch, 1, true, default)).ShouldBeTrue();

            _clock.Advance(Retention);
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeTrue();
            (await _store.PurgeAsync("orders", Retention, 1, default)).ShouldBe(1);
            (await Lookup.IsCommittedAsync("orders", "one", default)).ShouldBeFalse();
        }

        public async Task GivenAnOpenReservation() =>
            _reservation = await _store.BeginAsync("orders", "same", default);

        public async Task WhenACompetingReservationIsCancelled()
        {
            using var cancellation = new CancellationTokenSource();
            var waiting = _store.BeginAsync("orders", "same", cancellation.Token);
            cancellation.Cancel();
            _failure = await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        public async Task ThenOnlyTheOriginalReservationCanCommit()
        {
            _failure.ShouldBeAssignableTo<OperationCanceledException>();
            await _reservation!.CommitAsync(null, null, [], default);
            (await _store.BeginAsync("orders", "same", default)).ShouldBeNull();
        }

        public async Task GivenAPartlyDispatchedBatch()
        {
            await CommitAsync(_store, "orders", "one", "batch");
            _first = (await _store.ClaimAsync("orders", "one", Lease, default))!;
            (await _store.AdvanceAsync(_first, 1, false, default)).ShouldBeTrue();
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
        }

        public async Task WhenTheLeaseExpires()
        {
            _clock.Advance(Lease);
            _replacement = (await _store.ClaimAsync("orders", null, Lease, default))!;
        }

        public async Task ThenTheReplacementResumesAndFencesThePreviousWorker()
        {
            _replacement.NextIndex.ShouldBe(1);
            _replacement.LeaseId.ShouldNotBe(_first.LeaseId);
            (await _store.AdvanceAsync(_first, 2, true, default)).ShouldBeFalse();
            await _store.DeferAsync(_first, TimeSpan.Zero, default);
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            (await _store.AdvanceAsync(_replacement, 2, true, default)).ShouldBeTrue();
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
        }

        public async Task GivenADeferredBatch()
        {
            await CommitAsync(_store, "orders", "one", "batch");
            var first = await _store.ClaimAsync("orders", null, Lease, default);
            await _store.DeferAsync(first!, TimeSpan.FromSeconds(5), default);
        }

        public async Task WhenTheRetryDelayElapses()
        {
            _clock.Advance(TimeSpan.FromSeconds(4));
            (await _store.ClaimAsync("orders", null, Lease, default)).ShouldBeNull();
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        public async Task ThenOnlyTheMatchingOwnerAndIdCanClaimTheBatch()
        {
            (await _store.ClaimAsync("other", "one", Lease, default)).ShouldBeNull();
            (await _store.ClaimAsync("orders", "other", Lease, default)).ShouldBeNull();
            (await _store.ClaimAsync("orders", "one", Lease, default))!.Payload.ShouldBe("batch");
        }

        public async Task GivenOldRecentAndPendingReceiptsAcrossOwners()
        {
            await CommitAsync(_store, "orders", "one", null);
            await CommitAsync(_store, "orders", "two", null);
            await CommitAsync(_store, "other", "one", null);
            await CommitAsync(_store, "orders", "pending", "batch");
            _clock.Advance(TimeSpan.FromHours(2));
            await CommitAsync(_store, "orders", "recent", null);
        }

        public async Task WhenPurgingOneOwnerInPages()
        {
            foreach (var size in new[] { 1, 10, 10 })
            {
                _purged.Add(await _store.PurgeAsync("orders", Retention, size, default));
            }
        }

        public async Task ThenRecentForeignAndUndeliveredReceiptsRemain()
        {
            _purged.ShouldBe(new[] { 1, 1, 0 });
            (await _store.BeginAsync("orders", "recent", default)).ShouldBeNull();
            (await _store.BeginAsync("other", "one", default)).ShouldBeNull();
            (await _store.ClaimAsync("orders", "pending", Retention, default))!.Payload.ShouldBe("batch");
            await using var reservedAgain = await _store.BeginAsync("orders", "one", default);
            reservedAgain.ShouldNotBeNull();
        }

        public ValueTask DisposeAsync() => _reservation?.DisposeAsync() ?? default;
    }

    private static async Task CommitAsync(IOutboxStore store, string owner, string id, string? payload)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        await transaction!.CommitAsync(payload, null, [], default);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan interval) => _now += interval;
    }
}
