using FluentAssertions;

namespace Late4dTrain.Route66.Outbox.Tests;

public class InMemoryOutboxStoreTests
{
    private readonly ManualClock _clock = new();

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
            competing.IsCompleted.Should().BeFalse();
            if (commit)
            {
                await first!.CommitAsync(null, default);
            }
        }

        await using var second = await competing.WaitAsync(TimeSpan.FromSeconds(5));
        if (commit)
        {
            second.Should().BeNull();
        }
        else
        {
            second.Should().NotBeNull();
            await second!.CommitAsync("batch", default);
            (await store.ClaimAsync("orders", "same", TimeSpan.FromMinutes(1), default))!.Payload.Should().Be("batch");
        }
    }

    [Fact]
    public async Task CancellingAWaitingReservation_LeavesTheOriginalTransactionInControl()
    {
        var store = new InMemoryOutboxStore(_clock);
        await using var first = await store.BeginAsync("orders", "same", default);
        using var cancellation = new CancellationTokenSource();
        var waiting = store.BeginAsync("orders", "same", cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        await first!.CommitAsync(null, default);
        (await store.BeginAsync("orders", "same", default)).Should().BeNull();
    }

    [Fact]
    public async Task ExpiredLease_AllowsAReplacementToResumeAtTheSavedPosition()
    {
        var store = new InMemoryOutboxStore(_clock);
        var lease = TimeSpan.FromMinutes(1);
        await CommitAsync(store, "orders", "one", "batch");
        var first = await store.ClaimAsync("orders", "one", lease, default);
        (await store.AdvanceAsync(first!, 1, false, default)).Should().BeTrue();
        (await store.ClaimAsync("orders", null, lease, default)).Should().BeNull();

        _clock.Advance(lease);
        var second = await store.ClaimAsync("orders", null, lease, default);
        second!.NextIndex.Should().Be(1);
        second.LeaseId.Should().NotBe(first!.LeaseId);
        (await store.AdvanceAsync(first, 2, true, default)).Should().BeFalse();
        await store.DeferAsync(first, TimeSpan.Zero, default);
        (await store.ClaimAsync("orders", null, lease, default)).Should().BeNull();
        (await store.AdvanceAsync(second, 2, true, default)).Should().BeTrue();
        (await store.ClaimAsync("orders", null, lease, default)).Should().BeNull();
    }

    [Fact]
    public async Task ADeferredBatch_IsEligibleOnlyForItsOwnerOnceTheRetryDelayHasElapsed()
    {
        var store = new InMemoryOutboxStore(_clock);
        var lease = TimeSpan.FromMinutes(1);
        await CommitAsync(store, "orders", "one", "batch");
        var first = await store.ClaimAsync("orders", null, lease, default);
        await store.DeferAsync(first!, TimeSpan.FromSeconds(5), default);

        _clock.Advance(TimeSpan.FromSeconds(4));
        (await store.ClaimAsync("orders", null, lease, default)).Should().BeNull();
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await store.ClaimAsync("other", "one", lease, default)).Should().BeNull();
        (await store.ClaimAsync("orders", "other", lease, default)).Should().BeNull();
        (await store.ClaimAsync("orders", "one", lease, default))!.Payload.Should().Be("batch");
    }

    [Fact]
    public async Task Purge_RespectsOwnerAgeAndPageSizeAndKeepsUndeliveredMessages()
    {
        var store = new InMemoryOutboxStore(_clock);
        var retention = TimeSpan.FromHours(1);
        await CommitAsync(store, "orders", "one", null);
        await CommitAsync(store, "orders", "two", null);
        await CommitAsync(store, "other", "one", null);
        await CommitAsync(store, "orders", "pending", "batch");
        _clock.Advance(TimeSpan.FromHours(2));
        await CommitAsync(store, "orders", "recent", null);

        (await store.PurgeAsync("orders", retention, 1, default)).Should().Be(1);
        (await store.PurgeAsync("orders", retention, 10, default)).Should().Be(1);
        (await store.PurgeAsync("orders", retention, 10, default)).Should().Be(0);
        (await store.BeginAsync("orders", "recent", default)).Should().BeNull();
        (await store.BeginAsync("other", "one", default)).Should().BeNull();
        (await store.ClaimAsync("orders", "pending", retention, default))!.Payload.Should().Be("batch");
        await using var reservedAgain = await store.BeginAsync("orders", "one", default);
        reservedAgain.Should().NotBeNull();
    }

    private static async Task CommitAsync(IOutboxStore store, string owner, string id, string? payload)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        await transaction!.CommitAsync(payload, default);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan interval) => _now += interval;
    }
}
