using AutoFixture.Xunit2;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Inbox.Tests.Fixtures.RelationalInboxFixture;

namespace Late4dTrain.Route66.Inbox.Tests;

[Trait("Category", "Integration")]
public class RelationalInboxTests
{
    [SkippableTheory]
    [InlineAutoData(RelationalInboxFixture.SqlServer)]
    [InlineAutoData(RelationalInboxFixture.PostgreSql)]
    public Task IndependentEndpointsDeferGapsWithoutRepeatingProjectionEffects(string variable, Guid id) =>
        Task.Run(async () =>
        {
            await using var scenario = new OrderedProjectionFixture(variable, id);
            this.Given(_ => scenario.GivenTwoReplicasAndAnEnlistedProjection())
                .When(_ => scenario.WhenOneEndpointReceivesOneThenThree())
                .Then(_ => scenario.ThenOtherKeysAndSubscribersContinueWhileThreeWaits())
                .And(_ => scenario.AndTwoReplicasRaceThePredecessorAndReplay())
                .And(_ => scenario.AndOnlyThePermanentGapNeedsRepair())
                .BDDfy();
        });

    // Keep pooled PostgreSQL I/O on the thread pool through fixture cleanup, as in PostgreSqlReceiptTests.
    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer)]
    [InlineData(RelationalInboxFixture.PostgreSql)]
    public Task ACommittedOrderIsSkippedAfterRestartButAnotherApplicationHandlesTheSameId(string variable) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await fixture.CreateOrdersAsync();
            await using (var first = fixture.BuildProvider())
            {
                await fixture.DeliverAsync(first);
            }

            await using var restarted = fixture.BuildProvider();
            await fixture.DeliverAsync(restarted);
            Assert.Equal(1, fixture.HandlerCalls);
            Assert.Equal(1, Assert.Single(await fixture.CommittedAttemptsAsync()));
            Assert.Equal(42, Assert.Single(fixture.Notifications));

            await using var other = fixture.BuildProvider(new Uri($"https://example.org/other/{Guid.NewGuid():N}"));
            await fixture.DeliverAsync(other);
            Assert.Equal(new[] { 1, 2 }, await fixture.CommittedAttemptsAsync());
            Assert.Equal(new[] { 42, 42 }, fixture.Notifications);
            var query = Assert.IsAssignableFrom<IInboxWorkQuery>(restarted.GetRequiredService<IInboxStore>());
            var owner = restarted.GetRequiredService<InboxMaintenance>().Owner;
            var sample = await query.ReadWorkAsync(owner, TimeSpan.Zero, default);
            Assert.Equal(1, sample.Expired);
            Assert.NotNull(sample.OldestExpired);
            Assert.Equal(1, await PurgeReceiptsAsync(restarted));
            Assert.Equal(1, await PurgeReceiptsAsync(other));
        });

    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer)]
    [InlineData(RelationalInboxFixture.PostgreSql)]
    public Task HandlerFailureRollsBackTheOrderAndReceiptWhileInlineSendsRemainVisible(string variable) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await fixture.CreateOrdersAsync();
            await using var provider = fixture.BuildProvider();
            var failure = new InvalidOperationException("Order rejected.");
            fixture.AfterSend = () => throw failure;

            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.DeliverAsync(provider)));
            Assert.Empty(await fixture.CommittedAttemptsAsync());
            Assert.Equal(0, await PurgeReceiptsAsync(provider));
            Assert.Equal(42, Assert.Single(fixture.Notifications));

            fixture.AfterSend = null;
            await fixture.DeliverAsync(provider);
            Assert.Equal(2, Assert.Single(await fixture.CommittedAttemptsAsync()));
            Assert.Equal(new[] { 42, 42 }, fixture.Notifications);
            Assert.Equal(1, await PurgeReceiptsAsync(provider));
        });

    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer)]
    [InlineData(RelationalInboxFixture.PostgreSql)]
    public Task CancellationAfterTheWriteRollsBackEvenWhenTheHandlerReturnsNormally(string variable) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await fixture.CreateOrdersAsync();
            await using var provider = fixture.BuildProvider(retry: true);
            using var cancellation = new CancellationTokenSource();
            fixture.AfterSend = cancellation.Cancel;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.DeliverAsync(provider, cancellation.Token));
            Assert.Equal(1, fixture.HandlerCalls);
            Assert.Empty(await fixture.CommittedAttemptsAsync());
            Assert.Equal(0, await PurgeReceiptsAsync(provider));

            fixture.AfterSend = null;
            await fixture.DeliverAsync(provider);
            Assert.Equal(2, Assert.Single(await fixture.CommittedAttemptsAsync()));
            Assert.Equal(1, await PurgeReceiptsAsync(provider));
        });

    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer)]
    [InlineData(RelationalInboxFixture.PostgreSql)]
    public Task ALocalRetryCommitsOnlyTheSuccessfulAttemptAndSkipsRedelivery(string variable) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await fixture.CreateOrdersAsync();
            await using var provider = fixture.BuildProvider(retry: true);
            fixture.AfterSend = () =>
            {
                if (fixture.HandlerCalls == 1)
                {
                    throw new IOException("Retry the order.");
                }
            };

            await fixture.DeliverAsync(provider);
            Assert.Equal(2, fixture.HandlerCalls);
            Assert.Equal(2, Assert.Single(await fixture.CommittedAttemptsAsync()));

            await fixture.DeliverAsync(provider);
            Assert.Equal(2, fixture.HandlerCalls);
            Assert.Equal(new[] { 42, 42 }, fixture.Notifications);
            Assert.Equal(1, await PurgeReceiptsAsync(provider));
        });

    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer, true)]
    [InlineData(RelationalInboxFixture.SqlServer, false)]
    [InlineData(RelationalInboxFixture.PostgreSql, true)]
    [InlineData(RelationalInboxFixture.PostgreSql, false)]
    public Task AConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits(string variable, bool commit) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await using var firstProvider = fixture.BuildProvider();
            await using var secondProvider = fixture.BuildProvider();
            var store = firstProvider.GetRequiredService<IInboxStore>();
            var other = secondProvider.GetRequiredService<IInboxStore>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            await Task.WhenAll(store.InitializeAsync(token), other.InitializeAsync(token));
            var owner = firstProvider.GetRequiredService<InboxMaintenance>().Owner;
            var id = fixture.Incoming.MessageId;
            Task<IInboxTransaction?> concurrent;
            await using (var first = await store.BeginAsync(owner, id, token))
            {
                Assert.NotNull(first);
                Assert.Equal(0, await other.PurgeAsync(owner, TimeSpan.Zero, 10, token));
                concurrent = other.BeginAsync(owner, id, token);
                if (commit)
                {
                    await first.CommitAsync(token);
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
                await second.CommitAsync(token);
            }

            Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, token));
        });

    [SkippableTheory]
    [InlineData(RelationalInboxFixture.SqlServer)]
    [InlineData(RelationalInboxFixture.PostgreSql)]
    public Task PurgeHonoursTheRetentionPeriodBatchSizeAndOwnerAndAllowsRedeliveryAfterExpiry(string variable) =>
        Task.Run(async () =>
        {
            await using var fixture = new RelationalInboxFixture(variable);
            await using var provider = fixture.BuildProvider();
            var store = provider.GetRequiredService<IInboxStore>();
            await store.InitializeAsync(default);
            var owner = provider.GetRequiredService<InboxMaintenance>().Owner;
            var other = Guid.NewGuid().ToString("N");
            var id = fixture.Incoming.MessageId;
            var lookup = Assert.IsAssignableFrom<IInboxReceiptLookup>(store);
            Assert.False(await lookup.IsCommittedAsync(owner, id, default));
            await CommitAsync(store, owner, id);
            Assert.True(await lookup.IsCommittedAsync(owner, id, default));
            Assert.False(await lookup.IsCommittedAsync(other, id, default));
            Assert.False(await lookup.IsCommittedAsync(owner, "missing", default));
            await CommitAsync(store, owner, Guid.NewGuid().ToString("N"));
            await CommitAsync(store, other, id);

            Assert.Equal(0, await store.PurgeAsync(owner, TimeSpan.FromDays(1), 10, default));
            Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 1, default));
            Assert.Equal(1, await store.PurgeAsync(owner, TimeSpan.Zero, 10, default));
            Assert.False(await lookup.IsCommittedAsync(owner, id, default));
            Assert.True(await lookup.IsCommittedAsync(other, id, default));
            Assert.Equal(1, await store.PurgeAsync(other, TimeSpan.Zero, 10, default));
            await using var redelivery = await store.BeginAsync(owner, id, default);
            Assert.NotNull(redelivery);
        });

    private static async Task CommitAsync(IInboxStore store, string owner, string id)
    {
        await using var transaction = await store.BeginAsync(owner, id, default);
        Assert.NotNull(transaction);
        await transaction.CommitAsync(default);
    }
}
