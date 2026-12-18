using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Outbox.Tests.Fixtures;

// The same producer and operator protocol runs against all four stores. A new
// service provider reopens the storage before any recovery operations.
internal sealed class OutboxRecoveryFixture(Func<IOutboxStore> open, string source = "urn:orders")
    : IEventHandler<OutboxRecoveryFixture.Notice>, IAsyncDisposable
{
    public sealed record Notice(string Name) : IEvent;

    private readonly List<(string Name, string MessageId)> _sent = new();
    private ServiceProvider _replica = null!;
    private ProducerResult _result = null!;
    private OutboxFailure _batch = null!;
    private OutboxFailure _child = null!;
    private bool _offline = true;
    private OutboxDispatcher Dispatcher => _replica.GetRequiredService<OutboxDispatcher>();
    private OutboxRecovery Operator => _replica.GetRequiredService<OutboxRecovery>();
    private IOutboxRecoveryStore Store => (IOutboxRecoveryStore)Dispatcher.Store;

    private ServiceProvider Build(string? otherSource = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Notice>>(this);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(otherSource ?? source);
            routes.UseDirect(direct => direct.Publish<Notice>());
            routes.UseOutbox(options =>
            {
                options.ProducerOnly = true;
                options.MaxDeliveryAttempts = 1;
                options.UseStore(_ => open()).EnsureCreated();
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
    {
        _sent.Add((context.Message.Name, context.MessageId));
        return _offline && context.Message.Name != "A"
            ? Task.FromException(new IOException("private diagnostic text")) : Task.CompletedTask;
    }

    public async Task GivenAFailedBatchAndAnOverdueSchedule()
    {
        await using var original = Build();
        var producer = original.GetRequiredService<IProducerOutbox>();
        _result = await producer.ExecuteAsync("submit", "request", async (writer, ct) =>
        {
            await writer.PublishAsync(new Notice("A"), ct);
            await writer.PublishAsync(new Notice("B"), ct);
            await writer.PublishAsync(new Notice("C"), ct);
            await writer.SchedulePublishAsync(new Notice("D"), DateTimeOffset.UnixEpoch, ct);
        });
        _result.Status.ShouldBe(ProducerStatus.Committed);
        _sent.Select(m => m.Name).ShouldBe(new[] { "A", "B" });
    }

    public async Task WhenTheSecondWorkerSweeps()
    {
        _replica = Build();
        (await Dispatcher.DrainAsync()).ShouldBe(1);
        (await Dispatcher.DrainAsync()).ShouldBe(0);
        _sent.Select(m => m.Name).ShouldBe(new[] { "A", "B", "D" });
    }

    public async Task ThenBothFailuresAreFencedAndProtectedFromCleanup()
    {
        var probe = _replica.GetRequiredService<IWorkProbe>();
        var sample = (await probe.ReadAsync(DateTimeOffset.UtcNow, default)).ShouldNotBeNull();
        sample.Due.ShouldBe(0);
        sample.Quarantined.ShouldBe(2);
        sample.OldestOverdueSchedule.ShouldBe(DateTimeOffset.UnixEpoch);
        var first = (await Operator.ListAsync(pageSize: 1)).ShouldHaveSingleItem();
        var next = (await Operator.ListAsync(first.Id, 1)).ShouldHaveSingleItem();
        (await Operator.ListAsync(next.Id)).ShouldBeEmpty();
        var failures = new[] { first, next };
        _batch = failures.Single(f => f.NextIndex == 1);
        _child = failures.Single(f => f.NextIndex == 0);
        _child.DueAt.ShouldBe(DateTimeOffset.UnixEpoch);
        _child.Id.ShouldBe(_result.Schedules.Single().Id);
        _batch.MessageId.ShouldBe(_result.MessageIds[1]);
        _child.MessageId.ShouldBe(_result.MessageIds[3]);
        _batch.Reason.ShouldBe("send");
        _batch.Attempts.ShouldBe(1);
        _batch.Quarantined.ShouldBeTrue();
        _batch.PayloadDigest.Length.ShouldBe(64);
        var owner = Dispatcher.Owner;
        (await ((IOutboxReceiptLookup)Store).IsCommittedAsync(owner, _batch.Id, default)).ShouldBeTrue();
        (await Store.ClaimAsync(owner, _batch.Id, TimeSpan.FromSeconds(10), default)).ShouldBeNull();
        (await Store.PurgeAsync(owner, TimeSpan.Zero, 20, default)).ShouldBe(0);
        (await _replica.GetRequiredService<IProducerOutbox>().CancelAsync(_result.Schedules[0])).ShouldBeFalse();
        await using var foreign = Build("urn:foreign");
        var other = foreign.GetRequiredService<OutboxRecovery>();
        (await other.ListAsync()).ShouldBeEmpty();
        (await other.PreviewAsync(_batch.Id)).ShouldBeNull();
        (await other.ResumeAsync(_batch.Id, _batch.Revision, Guid.NewGuid(), "foreign")).ShouldBeFalse();
        (await Operator.ResumeAsync(_batch.Id, Guid.NewGuid(), Guid.NewGuid(), "stale")).ShouldBeFalse();
    }

    public async Task AndResumingTheChildDoesNotReleaseTheQuarantinedParent()
    {
        _offline = false;
        var operation = Guid.NewGuid();
        Task<bool> Resume() => Operator.ResumeAsync(_child.Id, _child.Revision, operation, "queue repaired");
        (await Task.WhenAll(Resume(), Resume())).ShouldBe(new[] { true, true });
        (await Operator.ResumeAsync(_child.Id, _child.Revision, operation, "changed")).ShouldBeFalse();
        var probe = _replica.GetRequiredService<IWorkProbe>();
        var resumed = (await probe.ReadAsync(DateTimeOffset.UtcNow, default)).ShouldNotBeNull();
        resumed.EligibleRetries.ShouldBe(1);
        resumed.OldestEligibleRetry.ShouldNotBeNull();
        resumed.OldestOverdueSchedule.ShouldBe(DateTimeOffset.UnixEpoch);
        (await Dispatcher.DrainAsync()).ShouldBe(1);
        (await probe.ReadAsync(DateTimeOffset.UtcNow, default)).ShouldNotBeNull().OldestOverdueSchedule.ShouldBeNull();
        (await Resume()).ShouldBeTrue();
        var child = (await Operator.PreviewAsync(_child.Id)).ShouldNotBeNull();
        child.Resumes.ShouldHaveSingleItem().OperationId.ShouldBe(operation);
        child.Quarantined.ShouldBeFalse();
        _sent.Last().ShouldBe(("D", _result.MessageIds[3]));
        (await Store.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(1);
        (await Operator.ListAsync()).ShouldHaveSingleItem().Id.ShouldBe(_batch.Id);
        var duplicate = await _replica.GetRequiredService<IProducerOutbox>().ExecuteAsync("submit", "request",
            (_, _) => throw new InvalidOperationException("The reservation must survive."));
        duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
        duplicate.MessageIds.ShouldBe(_result.MessageIds);
    }

    public async Task AndOnlyTheFailedMessageAndItsTailRunAgain()
    {
        var winners = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Operator.ResumeAsync(_batch.Id, _batch.Revision, Guid.NewGuid(), "service restored")));
        winners.Count(winner => winner).ShouldBe(1);
        (await Dispatcher.DrainAsync()).ShouldBe(1);
        (await Dispatcher.DrainAsync()).ShouldBe(0);
        (await Operator.ListAsync()).ShouldBeEmpty();
        _sent.Select(m => m.Name).ShouldBe(new[] { "A", "B", "D", "D", "B", "C" });
        _sent[4].MessageId.ShouldBe(_result.MessageIds[1]);
        _sent[5].MessageId.ShouldBe(_result.MessageIds[2]);
        (await Store.PurgeAsync(Dispatcher.Owner, TimeSpan.Zero, 20, default)).ShouldBe(1);
    }

    public async Task AndStaleFailuresCannotRewriteANewerLeaseOrCheckpoint()
    {
        var owner = Dispatcher.Owner;
        await using (var receipt = (await Store.BeginAsync(owner, "handler", default)).ShouldNotBeNull())
        {
            await receipt.CommitAsync("payload", null, [], default);
        }
        var old = (await Store.ClaimAsync(owner, "handler", TimeSpan.Zero, default)).ShouldNotBeNull();
        var leases = (IOutboxLeaseStore)Store;
        var minute = TimeSpan.FromMinutes(1);
        (await leases.TryRenewAsync(old, 0, minute, "expired", default)).ShouldBeFalse();
        var current = (await Store.ClaimAsync(owner, "handler", minute, default)).ShouldNotBeNull();
        (await leases.TryRenewAsync(old, 0, minute, "stale", default)).ShouldBeFalse();
        (await Store.TryFailAsync(old, 0, "old", Guid.NewGuid(), TimeSpan.Zero, default)).ShouldBeFalse();
        (await leases.TryRenewAsync(current, 0, minute, "attempt-0", default)).ShouldBeTrue();
        (await leases.TryRenewAsync(current, 0, minute, "duplicate", default)).ShouldBeFalse();
        (await Store.AdvanceAsync(current, 1, false, default)).ShouldBeTrue();
        (await leases.TryRenewAsync(current, 0, minute, null, default)).ShouldBeFalse();
        (await Store.TryFailAsync(current, 0, "old", Guid.NewGuid(), TimeSpan.Zero, default)).ShouldBeFalse();
        (await leases.TryRenewAsync(current, 1, minute, "attempt-1", default)).ShouldBeTrue();
        (await leases.TryRenewAsync(current, 1, TimeSpan.Zero, null, default)).ShouldBeTrue();
        var replacement = (await Store.ClaimAsync(owner, "handler", minute, default)).ShouldNotBeNull();
        replacement.AttemptData.ShouldBe("attempt-1");
        (await Store.AdvanceAsync(current, 2, true, default)).ShouldBeFalse();
        (await leases.TryRenewAsync(replacement, 1, minute, "overwrite", default)).ShouldBeFalse();
        (await Store.FindRecoveryAsync(owner, "handler", default)).ShouldBeNull();
        (await Store.TryFailAsync(replacement, 1, "deferred", null, TimeSpan.Zero, default)).ShouldBeTrue();
        var retry = (await Store.ClaimAsync(owner, "handler", TimeSpan.FromMinutes(1), default)).ShouldNotBeNull();
        retry.RecoveryData.ShouldBe("deferred");
        retry.AttemptData.ShouldBeNull();
        retry.NextIndex.ShouldBe(1);
        (await Store.AdvanceAsync(retry, 2, true, default)).ShouldBeTrue();
        (await leases.TryRenewAsync(retry, 2, minute, null, default)).ShouldBeFalse();
    }

    public async Task AndCorruptRecoveryDataCannotHideOrReleaseOtherQuarantines()
    {
        var owner = Dispatcher.Owner;
        foreach (var id in new[] { "bad-json", "bad-key", "bad-revision", "healthy" })
        {
            await using (var receipt = (await Store.BeginAsync(owner, id, default)).ShouldNotBeNull())
            {
                await receipt.CommitAsync("payload", null, [], default);
            }
            var claim = (await Store.ClaimAsync(owner, id, TimeSpan.FromMinutes(1), default)).ShouldNotBeNull();
            var record = OutboxFailure.Record(claim, 0, "message", "send", null, DateTimeOffset.UtcNow, Dispatcher.Settings);
            var data = id switch
            {
                "bad-json" => "{",
                "bad-key" => JsonSerializer.Serialize(record).Replace("bad-key", "healthy"),
                _ => JsonSerializer.Serialize(record)
            };
            var marker = id == "bad-revision" ? Guid.NewGuid() : record.Revision;
            (await Store.TryFailAsync(claim, 0, data, marker, TimeSpan.Zero, default)).ShouldBeTrue();
        }

        var page = await Operator.ListAsync(pageSize: 3);
        page.Select(item => item.Id).ShouldBe(new[] { "bad-json", "bad-key", "bad-revision" });
        foreach (var item in page)
        {
            item.Reason.ShouldBe("invalid_record");
            item.CanResume.ShouldBeFalse();
            var preview = (await Operator.PreviewAsync(item.Id)).ShouldNotBeNull();
            preview.Reason.ShouldBe(item.Reason);
            preview.Revision.ShouldBe(item.Revision);
            (await Operator.ResumeAsync(item.Id, item.Revision, Guid.NewGuid(), "retry")).ShouldBeFalse();
        }
        var healthy = (await Operator.ListAsync(page.Last().Id, 1)).ShouldHaveSingleItem();
        healthy.Id.ShouldBe("healthy");
        healthy.CanResume.ShouldBeTrue();
        (await Store.ClaimAsync(owner, null, TimeSpan.FromMinutes(1), default)).ShouldBeNull();
    }

    public ValueTask DisposeAsync() => _replica?.DisposeAsync() ?? default;
}
