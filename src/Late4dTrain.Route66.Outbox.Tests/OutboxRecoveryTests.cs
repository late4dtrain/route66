using System.Text.Json.Nodes;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxRecoveryTests
{
    [Theory]
    [AutoData]
    public async Task QuarantineAndResumePreserveTheFailedCursorAndScheduledChild(Guid id)
    {
        var store = new InMemoryOutboxStore();
        await using var recovery = new OutboxRecoveryFixture(() => store, $"urn:orders:{id:N}");
        this.Given(_ => recovery.GivenAFailedBatchAndAnOverdueSchedule())
            .When(_ => recovery.WhenTheSecondWorkerSweeps())
            .Then(_ => recovery.ThenBothFailuresAreFencedAndProtectedFromCleanup())
            .And(_ => recovery.AndResumingTheChildDoesNotReleaseTheQuarantinedParent())
            .And(_ => recovery.AndOnlyTheFailedMessageAndItsTailRunAgain())
            .And(_ => recovery.AndStaleFailuresCannotRewriteANewerLeaseOrCheckpoint())
            .And(_ => recovery.AndCorruptRecoveryDataCannotHideOrReleaseOtherQuarantines())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AQuarantinedHandlerReceiptBlocksDuplicatesUntilAnAuditedResume(bool expire, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandlerWithABoundedBudget())
                .When(_ => scenario.WhenDispatchFailsUntilTheBudgetIsSpent(expire))
                .Then(_ => scenario.ThenDuplicatesCannotRunTheHandlerOrBypassQuarantine(expire))
                .And(_ => scenario.AndTheSameOperationCannotResumeANewerQuarantine())
                .And(_ => scenario.AndResumePreservesEachOutgoingIdentityAndResetsTheBudgetAtEachCheckpoint())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ExpiredAttemptsCannotBypassTheRetryBudget(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandlerWithABoundedBudget())
                .When(_ => scenario.WhenTheLeaseExpiresDuringEveryAttempt())
                .Then(_ => scenario.ThenTheWorkerReconcilesEachUnknownDeliveryOnce())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("route66.outbox.delivery.attempts")]
    [InlineAutoData("route66.outbox.delivery.failures")]
    [InlineAutoData("route66.outbox.leases.lost")]
    public async Task ListenerFailuresDoNotChangeAttemptAccounting(string instrument, Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAnEnrolledHandlerWithABoundedBudget();
            using var listener = new Testing.ThrowingMeterListener(scenario.Metrics, instrument);
            await scenario.WhenTheLeaseExpiresDuringEveryAttempt();
            await scenario.ThenTheWorkerReconcilesEachUnknownDeliveryOnce();
            listener.ThenTheListenerRan();
        }
    }

    [Theory]
    [AutoData]
    public async Task UnreadableTextIsVisibleAndBlockedInQuarantine(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandlerWithABoundedBudget())
                .When(_ => scenario.WhenAQuarantineContainsInvalidUtf16())
                .Then(_ => scenario.ThenTheBadRecordCannotBeResumed())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("payload")]
    [InlineAutoData("cursor")]
    [InlineAutoData("schedule")]
    public async Task RetryRefusesToSendWorkThatDisagreesWithItsFailureRecord(string conflict, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnEnrolledHandlerWithABoundedBudget())
                .And(_ => scenario.AndTheClaimNoLongerMatchesTheSavedFailure(conflict))
                .When(_ => scenario.WhenTheDestinationRecovers())
                .Then(_ => scenario.ThenTheOriginalEvidenceIsQuarantinedWithoutSending())
                .BDDfy();
        }
    }

    public sealed record Submit : ICommand;
    public sealed record Notice(string Name) : IEvent;

    public sealed class Scenario : TimeProvider, ICommandHandler<Submit>, IEventHandler<Notice>, IAsyncDisposable
    {
        private readonly List<(string Name, string Id)> _deliveries = new();
        private readonly Guid _operation = Guid.NewGuid();
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private ServiceProvider _services = null!;
        private MetricCollector<long> _failures = null!;
        private OutboxFailure _failure = null!;
        private int _handlers;
        private string? _blocked = "B";
        private bool _expire;
        private OutboxRecovery Operator => _services.GetRequiredService<OutboxRecovery>();
        private OutboxDispatcher Worker => _services.GetRequiredService<OutboxDispatcher>();
        public Route66Metrics Metrics => _services.GetRequiredService<Route66Metrics>();
        public override DateTimeOffset GetUtcNow() => _now;

        public void GivenAnEnrolledHandlerWithABoundedBudget()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton<ICommandHandler<Submit>>(this);
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:shop");
                routes.UseDirect(direct =>
                {
                    direct.Send<Submit>();
                    direct.Publish<Notice>();
                });
                routes.UseOutbox(options =>
                {
                    options.For<Submit>();
                    options.UseInMemoryStore();
                    options.RetryDelay = TimeSpan.FromSeconds(10);
                    options.LeaseDuration = TimeSpan.FromSeconds(6);
                    options.MaxDeliveryAttempts = 2;
                    options.MaxDeliveryAge = TimeSpan.FromSeconds(30);
                    options.Retention = TimeSpan.FromSeconds(1);
                });
            });
            _services = services.BuildServiceProvider(validateScopes: true);
            _failures = new MetricCollector<long>(_services.GetRequiredService<Route66Metrics>().Meter, "route66.outbox.delivery.failures");
        }

        private async Task SubmitAsync()
        {
            using var input = MessageScope.BeginSendingAs(new MessageMetadata("input", "order", null));
            await _services.GetRequiredService<ICommandRouter>().SendAsync(new Submit());
        }

        public async Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            _handlers++;
            foreach (var name in new[] { "A", "B", "C" })
            {
                await context.PublishAsync(new Notice(name), token);
            }
        }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            _deliveries.Add((context.Message.Name, context.MessageId));
            if (_expire && context.Message.Name == _blocked)
                _now += Worker.Settings.LeaseDuration;
            return context.Message.Name == _blocked ? Task.FromException(new IOException("Offline")) : Task.CompletedTask;
        }

        public async Task WhenTheLeaseExpiresDuringEveryAttempt()
        {
            // Move the store's UTC clock past the fence while the worker is paused.
            _expire = true;
            await SubmitAsync();
            await Worker.DrainAsync();
        }

        public async Task ThenTheWorkerReconcilesEachUnknownDeliveryOnce()
        {
            _deliveries.Select(m => m.Name).ShouldBe(new[] { "A", "B" });
            (await Worker.DrainAsync()).ShouldBe(0);
            _now += Worker.Settings.RetryDelay;
            (await Worker.DrainAsync()).ShouldBe(2);
            (await Worker.DrainAsync()).ShouldBe(0);
            _deliveries.Select(m => m.Name).ShouldBe(new[] { "A", "B", "B" });
            var failure = (await Operator.ListAsync()).ShouldHaveSingleItem();
            failure.Reason.ShouldBe("delivery_unknown");
            failure.NextIndex.ShouldBe(1);
            failure.Attempts.ShouldBe(2);
            failure.TotalFailures.ShouldBe(2);
            _deliveries[1].Id.ShouldBe(failure.MessageId);
            _deliveries[2].Id.ShouldBe(failure.MessageId);
        }

        public async Task WhenDispatchFailsUntilTheBudgetIsSpent(bool expire)
        {
            await SubmitAsync();
            (await Operator.ListAsync()).ShouldBeEmpty();
            _now += TimeSpan.FromSeconds(9);
            (await Worker.DrainAsync()).ShouldBe(0);
            _now += TimeSpan.FromSeconds(expire ? 21 : 1);
            (await Worker.DrainAsync()).ShouldBe(1);
            _failure = (await Operator.ListAsync()).ShouldHaveSingleItem();
        }

        public async Task AndTheClaimNoLongerMatchesTheSavedFailure(string conflict)
        {
            await SubmitAsync();
            _now += TimeSpan.FromSeconds(10);
            var store = (IOutboxRecoveryStore)Worker.Store;
            var batch = (await store.ClaimAsync(Worker.Owner, null, TimeSpan.FromMinutes(1), default)).ShouldNotBeNull();
            var saved = JsonNode.Parse(batch.RecoveryData!)!;
            switch (conflict)
            {
                case "payload": saved["PayloadDigest"] = DeliveryIdentity.ConsumerKey("original"); break;
                case "cursor": saved["NextIndex"] = 2; break;
                case "schedule": saved["DueAt"] = DateTimeOffset.UnixEpoch; break;
            }
            (await store.TryFailAsync(batch, batch.NextIndex, saved.ToJsonString(), null, TimeSpan.Zero, default)).ShouldBeTrue();
            _failure = (await Operator.PreviewAsync(batch.Id)).ShouldNotBeNull();
        }

        public async Task WhenAQuarantineContainsInvalidUtf16()
        {
            await SubmitAsync();
            _now += TimeSpan.FromSeconds(10);
            var store = (IOutboxRecoveryStore)Worker.Store;
            var batch = (await store.ClaimAsync(Worker.Owner, null, TimeSpan.FromMinutes(1), default)).ShouldNotBeNull();
            (await store.TryFailAsync(batch, batch.NextIndex, "\ud800", _operation, TimeSpan.Zero, default)).ShouldBeTrue();
            _failure = (await Operator.PreviewAsync(batch.Id)).ShouldNotBeNull();
        }

        public async Task ThenTheBadRecordCannotBeResumed()
        {
            _failure.CanResume.ShouldBeFalse();
            _failure.Reason.ShouldBe("invalid_record");
            _failure.Revision.ShouldBe(_operation);
            (await Operator.ListAsync()).ShouldHaveSingleItem().Id.ShouldBe(_failure.Id);
            (await Operator.ResumeAsync(_failure.Id, _operation, Guid.NewGuid(), "retry")).ShouldBeFalse();
            (await Worker.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenTheDestinationRecovers()
        {
            _blocked = null;
            (await Worker.DrainAsync()).ShouldBe(1);
        }

        public async Task ThenTheOriginalEvidenceIsQuarantinedWithoutSending()
        {
            _deliveries.Select(m => m.Name).ShouldBe(new[] { "A", "B" });
            var blocked = (await Operator.ListAsync()).ShouldHaveSingleItem();
            blocked.Reason.ShouldBe("snapshot_conflict");
            blocked.PayloadDigest.ShouldBe(_failure.PayloadDigest);
            blocked.DueAt.ShouldBe(_failure.DueAt);
            blocked.NextIndex.ShouldBe(_failure.NextIndex);
            blocked.TotalFailures.ShouldBe(_failure.TotalFailures);
            (await Operator.ResumeAsync(blocked.Id, blocked.Revision, Guid.NewGuid(), "checked")).ShouldBeTrue();
            (await Worker.DrainAsync()).ShouldBe(1);
            var next = (await Operator.ListAsync()).ShouldHaveSingleItem();
            next.Reason.ShouldBe("snapshot_conflict");
            next.Resumes.ShouldHaveSingleItem();
            _deliveries.Count.ShouldBe(2);
        }

        public async Task ThenDuplicatesCannotRunTheHandlerOrBypassQuarantine(bool expire)
        {
            _failure.NextIndex.ShouldBe(1);
            _failure.Attempts.ShouldBe(expire ? 1 : 2);
            _failure.Reason.ShouldBe(expire ? "budget_expired" : "send");
            _now += TimeSpan.FromDays(1);
            (await Worker.DrainAsync()).ShouldBe(0);
            await SubmitAsync();
            _handlers.ShouldBe(1);
            _deliveries.Count.ShouldBe(expire ? 2 : 3);
            _failures.GetMeasurementSnapshot().Select(m => m.Tags["route66.outcome"])
                .ShouldBe(new object[] { "deferred", "quarantined" });
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Operator.ResumeAsync(_failure.Id, _failure.Revision, _operation, " "));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Operator.ResumeAsync(_failure.Id, _failure.Revision, _operation, "retry\ud800"));
            (await Operator.ListAsync()).ShouldHaveSingleItem().Revision.ShouldBe(_failure.Revision);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                Operator.ResumeAsync(_failure.Id, _failure.Revision, _operation, "retry", cancelled.Token));
        }

        public async Task AndTheSameOperationCannotResumeANewerQuarantine()
        {
            Task<bool> Repeat() => Operator.ResumeAsync(_failure.Id, _failure.Revision, _operation, "retry");
            (await Repeat()).ShouldBeTrue();
            (await Worker.DrainAsync()).ShouldBe(1);
            (await Operator.ListAsync()).ShouldBeEmpty();
            _now += TimeSpan.FromSeconds(10);
            (await Worker.DrainAsync()).ShouldBe(1);
            var next = (await Operator.ListAsync()).ShouldHaveSingleItem();
            next.Attempts.ShouldBe(2);
            next.TotalFailures.ShouldBe(_failure.TotalFailures + 2);
            next.Revision.ShouldNotBe(_failure.Revision);
            (await Repeat()).ShouldBeTrue();
            (await Operator.ResumeAsync(next.Id, next.Revision, _operation, "retry")).ShouldBeFalse();
            (await Worker.DrainAsync()).ShouldBe(0);
            _failure = next;
        }

        public async Task AndResumePreservesEachOutgoingIdentityAndResetsTheBudgetAtEachCheckpoint()
        {
            _blocked = "C";
            (await Operator.ResumeAsync(_failure.Id, _failure.Revision, Guid.NewGuid(), "destination fixed")).ShouldBeTrue();
            (await Worker.DrainAsync()).ShouldBe(1);
            var tail = (await Operator.PreviewAsync(_failure.Id)).ShouldNotBeNull();
            tail.NextIndex.ShouldBe(2);
            tail.Attempts.ShouldBe(1);
            tail.Quarantined.ShouldBeFalse();
            tail.Resumes.Count.ShouldBe(2);
            _blocked = null;
            _now += TimeSpan.FromSeconds(10);
            (await Worker.DrainAsync()).ShouldBe(1);
            _deliveries.Count(m => m.Name == "A").ShouldBe(1);
            _deliveries.Where(m => m.Name == "B").Select(m => m.Id).Distinct().ShouldHaveSingleItem().ShouldBe(_failure.MessageId);
            _deliveries.TakeLast(2).ShouldBe(new[] { ("C", tail.MessageId!), ("C", tail.MessageId!) });
            await SubmitAsync();
            _handlers.ShouldBe(1);
        }

        public async ValueTask DisposeAsync()
        {
            _failures?.Dispose();
            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
    }
}
