using Late4dTrain.Route66.Diagnostics;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests.Fixtures;

internal sealed class OutboxWorkFixture(Func<IOutboxStore> open)
{
    private readonly IOutboxStore _first = open();
    private readonly IOutboxStore _replica = open();
    private WorkSample[] _samples = null!;

    public void Run()
    {
        try
        {
            this.Given(_ => GivenTenDueBatchesAndAFutureSchedule())
                .When(_ => WhenTwoReplicasReadTheBacklog())
                .Then(_ => ThenBothSeeTenAndNeitherClaimsWork())
                .And(_ => AndAnOverdueScheduleKeepsItsOriginalDeadlineAcrossRetry())
                .BDDfy();
        }
        finally
        {
            (_first as IDisposable)?.Dispose();
            if (!ReferenceEquals(_replica, _first)) (_replica as IDisposable)?.Dispose();
        }
    }

    private static Task<WorkSample> ReadAsync(IOutboxStore store) =>
        ((IOutboxWorkQuery)store).ReadWorkAsync("app", TimeSpan.Zero, default);

    private async Task GivenTenDueBatchesAndAFutureSchedule()
    {
        await _first.InitializeAsync(default);
        for (var index = 0; index < 10; index++)
        {
            await using var batch = (await _first.BeginAsync("app", $"batch{index}", default)).ShouldNotBeNull();
            await batch.CommitAsync("pending", null, [], default);
        }
        await using var foreign = (await _first.BeginAsync("another", "foreign", default)).ShouldNotBeNull();
        await foreign.CommitAsync("pending", null, [], default);
        await using var parent = (await _first.BeginAsync("app", "order", default)).ShouldNotBeNull();
        await parent.CommitAsync(null, null, [new OutboxSchedule("future", "later", DateTimeOffset.UtcNow.AddDays(1))], default);
    }

    private async Task WhenTwoReplicasReadTheBacklog() =>
        _samples = await Task.WhenAll(ReadAsync(_first), ReadAsync(_replica));

    private async Task ThenBothSeeTenAndNeitherClaimsWork()
    {
        foreach (var sample in _samples)
        {
            sample.Estimated.ShouldBeFalse();
            sample.Due.ShouldBe(10);
            sample.OldestDue.ShouldNotBeNull();
            sample.OldestOverdueSchedule.ShouldBeNull();
            sample.Quarantined.ShouldBe(0);
            sample.Leased.ShouldBe(0);
            sample.Expired.ShouldBe(0);
        }
        _samples[0].OldestDue.ShouldBe(_samples[1].OldestDue);
        var active = (await _replica.ClaimAsync("app", "batch0", TimeSpan.FromMinutes(2), default)).ShouldNotBeNull();
        var sampleAfterClaim = await ReadAsync(_first);
        sampleAfterClaim.Leased.ShouldBe(1);
        sampleAfterClaim.Due.ShouldBe(9);
        (await _replica.AdvanceAsync(active, 1, true, default)).ShouldBeTrue();
        var completed = await ReadAsync(_first);
        completed.Expired.ShouldBe(1);
        completed.OldestExpired.ShouldNotBeNull();
        (await _first.PurgeAsync("app", TimeSpan.Zero, 5, default)).ShouldBe(1);
    }

    private async Task AndAnOverdueScheduleKeepsItsOriginalDeadlineAcrossRetry()
    {
        await using var receipt = (await _first.BeginAsync("app", "order2", default)).ShouldNotBeNull();
        await receipt.CommitAsync(null, null, [new OutboxSchedule("due", "now", DateTimeOffset.UnixEpoch)], default);
        var claim = (await _replica.ClaimAsync("app", "due", TimeSpan.FromMinutes(2), default)).ShouldNotBeNull();
        var recovery = (IOutboxRecoveryStore)_replica;
        (await recovery.TryFailAsync(claim, 0, "failure", null, TimeSpan.FromHours(1), default)).ShouldBeTrue();
        var sample = await ReadAsync(_first);
        sample.Due.ShouldBe(9);
        sample.EligibleRetries.ShouldBe(0);
        sample.OldestEligibleRetry.ShouldBeNull();
        sample.OldestOverdueSchedule.ShouldBe(DateTimeOffset.UnixEpoch);
        (await _first.ClaimAsync("app", "due", TimeSpan.FromMinutes(2), default)).ShouldBeNull();
    }
}
