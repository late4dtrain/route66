using Late4dTrain.Route66.Outbox.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using static Late4dTrain.Route66.Outbox.Tests.Fixtures.RelationalOutboxFixture;

namespace Late4dTrain.Route66.Outbox.Tests;

[Trait("Category", "Integration")]
public class RelationalOutboxTests
{
    [SkippableTheory]
    [InlineData(RelationalOutboxFixture.SqlServer)]
    [InlineData(RelationalOutboxFixture.PostgreSql)]
    public async Task HandlerFailureRollsBackTheOrderReceiptAndMessagesSoTheSameDeliveryCanRetry(string variable)
    {
        await using var fixture = new RelationalOutboxFixture(variable);
        await fixture.CreateOrdersAsync();
        await using var provider = fixture.BuildProvider();
        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();
        fixture.HandlerFailure = new InvalidOperationException("Order rejected.");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DeliverAsync(provider));

        Assert.Same(fixture.HandlerFailure, failure);
        Assert.Equal(0, await fixture.OrderCountAsync());
        Assert.Equal(0, await dispatcher.DrainAsync());
        Assert.Empty(fixture.Reservations);
        Assert.Empty(fixture.Publications);

        fixture.HandlerFailure = null;
        await fixture.DeliverAsync(provider);
        await fixture.DeliverAsync(provider);

        Assert.Equal(2, fixture.HandlerCalls);
        Assert.Equal(1, await fixture.OrderCountAsync());
        Assert.Equal(new Reservation(42, 1), Assert.Single(fixture.Reservations));
        Assert.Equal(42, Assert.Single(fixture.Publications).OrderId);
        Assert.Equal(1, await fixture.NewStore().PurgeAsync(dispatcher.Owner, TimeSpan.Zero, 10, default));
    }

    [SkippableTheory]
    [InlineData(RelationalOutboxFixture.SqlServer)]
    [InlineData(RelationalOutboxFixture.PostgreSql)]
    public async Task PublicationFailureCommitsAndAnotherProviderResumesAtTheFailedMessageWithItsOriginalIdentity(string variable)
    {
        await using var fixture = new RelationalOutboxFixture(variable);
        await fixture.CreateOrdersAsync();
        fixture.FailPublication = true;
        await using (var first = fixture.BuildProvider())
        {
            await fixture.DeliverAsync(first);
        }

        Assert.Equal(1, await fixture.OrderCountAsync());
        Assert.Equal(new Reservation(42, 1), Assert.Single(fixture.Reservations));
        var failed = Assert.Single(fixture.Publications);
        Assert.Equal(42, failed.OrderId);
        Assert.NotEqual(fixture.Incoming.MessageId, failed.MessageId);
        Assert.Equal(fixture.Incoming.CorrelationId, failed.CorrelationId);
        Assert.Equal(fixture.Incoming.MessageId, failed.CausationId);

        fixture.FailPublication = false;
        await using var restarted = fixture.BuildProvider();
        var dispatcher = restarted.GetRequiredService<OutboxDispatcher>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await dispatcher.DrainAsync(timeout.Token) == 0)
        {
            await Task.Delay(10, timeout.Token);
        }

        await fixture.DeliverAsync(restarted);
        Assert.Equal(1, fixture.HandlerCalls);
        Assert.Equal(1, await fixture.OrderCountAsync());
        Assert.Single(fixture.Reservations);
        Assert.Equal(new[] { failed, failed }, fixture.Publications);
        Assert.Equal(0, await dispatcher.DrainAsync());
        Assert.Equal(1, await fixture.NewStore().PurgeAsync(dispatcher.Owner, TimeSpan.Zero, 10, default));
    }

    [SkippableTheory]
    [InlineData(RelationalOutboxFixture.SqlServer, true)]
    [InlineData(RelationalOutboxFixture.SqlServer, false)]
    [InlineData(RelationalOutboxFixture.PostgreSql, true)]
    [InlineData(RelationalOutboxFixture.PostgreSql, false)]
    public async Task ConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits(string variable, bool commit)
    {
        await using var fixture = new RelationalOutboxFixture(variable);
        var store = fixture.NewStore();
        var other = fixture.NewStore();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await Task.WhenAll(store.InitializeAsync(token), other.InitializeAsync(token));
        var owner = Guid.NewGuid().ToString("N");
        var id = fixture.Incoming.MessageId;
        Task<IOutboxTransaction?> concurrent;
        await using (var first = await store.BeginAsync(owner, id, token))
        {
            Assert.NotNull(first);
            concurrent = other.BeginAsync(owner, id, token);
            if (commit)
            {
                await first.CommitAsync(null, null, [], token);
            }
        }

        await using var second = await concurrent;
        if (commit)
        {
            Assert.Null(second);
        }
        else
        {
            Assert.NotNull(second);
            await second.CommitAsync(null, null, [], token);
        }

        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, token));
    }

    [SkippableTheory]
    [InlineData(RelationalOutboxFixture.SqlServer)]
    [InlineData(RelationalOutboxFixture.PostgreSql)]
    public async Task ReclaimingAnExpiredLeaseRetainsProgressAndFencesThePreviousWorker(string variable)
    {
        await using var fixture = new RelationalOutboxFixture(variable);
        var store = fixture.NewStore();
        var other = fixture.NewStore();
        await store.InitializeAsync(default);
        var owner = Guid.NewGuid().ToString("N");
        var id = fixture.Incoming.MessageId;
        var lookup = Assert.IsAssignableFrom<IOutboxReceiptLookup>(other);
        Assert.False(await lookup.IsCommittedAsync(owner, id, default));
        await CommitAsync(store, owner, id, "batch");
        Assert.True(await lookup.IsCommittedAsync(owner, id, default));
        Assert.False(await lookup.IsCommittedAsync(Guid.NewGuid().ToString("N"), id, default));
        Assert.False(await lookup.IsCommittedAsync(owner, "missing", default));

        var lease = TimeSpan.FromMinutes(1);
        var first = await store.ClaimAsync(owner, id, lease, default);
        Assert.NotNull(first);
        Assert.True(await lookup.IsCommittedAsync(owner, id, default));
        Assert.True(await store.AdvanceAsync(first, 1, false, default));
        Assert.Equal(0, await other.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        await store.DeferAsync(first, TimeSpan.Zero, default);

        // The next worker disappears after claiming the remaining message.
        var abandoned = await store.ClaimAsync(owner, id, TimeSpan.FromMilliseconds(1), default);
        Assert.NotNull(abandoned);
        Assert.Equal(1, abandoned.NextIndex);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        OutboxBatch? reclaimed;
        while ((reclaimed = await other.ClaimAsync(owner, null, lease, timeout.Token)) is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.Equal(id, reclaimed.Id);
        Assert.Equal("batch", reclaimed.Payload);
        Assert.Equal(1, reclaimed.NextIndex);
        Assert.NotEqual(abandoned.LeaseId, reclaimed.LeaseId);
        Assert.False(await store.AdvanceAsync(abandoned, 2, true, default));
        await store.DeferAsync(abandoned, TimeSpan.Zero, default);
        Assert.Null(await store.ClaimAsync(owner, id, lease, default));
        Assert.True(await other.AdvanceAsync(reclaimed, 2, true, default));
        Assert.True(await lookup.IsCommittedAsync(owner, id, default));
        Assert.Null(await store.ClaimAsync(owner, null, lease, default));
        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        Assert.False(await lookup.IsCommittedAsync(owner, id, default));
    }

    [SkippableTheory]
    [InlineData(RelationalOutboxFixture.SqlServer)]
    [InlineData(RelationalOutboxFixture.PostgreSql)]
    public async Task PurgeHonoursTheRetentionWindowBatchSizeAndApplicationOwner(string variable)
    {
        await using var fixture = new RelationalOutboxFixture(variable);
        var store = fixture.NewStore();
        await store.InitializeAsync(default);
        var owner = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        var id = fixture.Incoming.MessageId;
        await CommitAsync(store, owner, id, null);
        await CommitAsync(store, owner, Guid.NewGuid().ToString("N"), null);
        await CommitAsync(store, other, id, null);

        Assert.Equal(0, await store.PurgeAsync(owner, TimeSpan.FromDays(1), 10, default));
        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 1, default));
        Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
        Assert.Equal(1, await store.PurgeAsync(other, TimeSpan.Zero, 10, default));
    }

    private static async Task CommitAsync(IOutboxStore store, string owner, string id, string? payload)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        Assert.NotNull(transaction);
        await transaction.CommitAsync(payload, null, [], default);
    }
}
