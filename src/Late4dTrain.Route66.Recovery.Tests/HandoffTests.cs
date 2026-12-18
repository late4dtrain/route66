using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests;

namespace Late4dTrain.Route66.Recovery.Tests;

public class HandoffTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AnInterruptedWriteKeepsTheBrokerResponsibleUntilTheRetryIsDurable(bool committed, HandoffFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAStoreThatFailsOnce(committed))
                .When(_ => fixture.WhenTheHandoffIsInterrupted())
                .Then(_ => fixture.ThenRedeliveryLeavesJustOnePendingCopy(committed))
                .BDDfy();
        }
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("malformed")]
    [InlineData("predicate")]
    [InlineData("classifier")]
    [InlineData("cancellation")]
    [InlineData("defer")]
    [InlineData("disabled")]
    [InlineData("limit")]
    public async Task OnlyRetryableHandlersParticipateInHandoff(string mode)
    {
        var projection = new Projection();
        var memory = new InMemoryRecoveryStore();
        await using var services = Build(memory, new Clock(), projection, retry: mode != "disabled",
            predicate: _ => mode == "classifier" ? throw new IOException() : mode != "predicate",
            configure: policy => { if (mode == "limit") policy.MaxBodyBytes = 1; });
        var endpoint = services.GetRequiredService<BrokerEndpoint>();
        var worker = services.GetRequiredService<RecoveryDispatcher>();
        projection.Error = mode switch
        {
            "reject" => new DeadLetterMessageException("invalid"),
            "cancellation" => new OperationCanceledException(),
            "defer" => new DeferDeliveryException("missing"),
            _ => new IOException()
        };
        var input = Input(contract: "submit", body: mode == "malformed" ? [0] : JsonSerializer.SerializeToUtf8Bytes(new Submit(1)));
        if (mode == "cancellation") await Assert.ThrowsAsync<OperationCanceledException>(() => worker.ProcessAsync(endpoint, input));
        else if (mode == "limit") await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessAsync(endpoint, input));
        else (await worker.ProcessAsync(endpoint, input)).IsHandled.ShouldBe(mode is "defer" or "disabled");
        projection.Calls.ShouldBe(mode switch { "malformed" => 0, "limit" => 3, _ => 1 });
        (await worker.ListAsync()).Count.ShouldBe(mode is "defer" or "disabled" ? 1 : 0);
    }

    [Theory]
    [InlineData(null, "endpoint_missing")]
    [InlineData("changed", "binding_changed")]
    public async Task RemovedOrReboundEndpointsCannotInheritAPendingDelivery(string? binding, string code)
    {
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var original = Build(store, clock, projection, retry: false);
        await original.GetRequiredService<RecoveryDispatcher>().ProcessAsync(original.GetRequiredService<BrokerEndpoint>(), Input());
        await using var replacement = Build(store, clock, projection, binding: binding);
        var worker = replacement.GetRequiredService<RecoveryDispatcher>();
        clock.Advance(2);
        (await worker.DrainAsync()).ShouldBe(1);
        var blocked = (await worker.ListAsync()).ShouldHaveSingleItem();
        blocked.BlockedReason.ShouldBe(code);
        blocked.CanResume.ShouldBeFalse();
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ResumeAsync(blocked.Key, blocked.Revision, "op", "no route"));
        projection.Calls.ShouldBe(1);
    }

    [Theory]
    [AutoData]
    public async Task AReplayWithoutItsSubscriberPreservesTheDeliveryUntilTheHandlerReturns(Guid id)
    {
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var original = Build(store, clock, projection, retry: false);
        await original.GetRequiredService<RecoveryDispatcher>().ProcessAsync(
            original.GetRequiredService<BrokerEndpoint>(), Input(id.ToString()));

        await using var missing = Build(store, clock, projection, subscribe: false);
        var worker = missing.GetRequiredService<RecoveryDispatcher>();
        var endpoint = missing.GetRequiredService<BrokerEndpoint>();
        // Optional events on the live receiver still tolerate an empty subscriber group.
        (await worker.ProcessAsync(endpoint, Input("unrelated"))).IsHandled.ShouldBeTrue();
        clock.Advance(1);
        (await worker.DrainAsync()).ShouldBe(1);
        var parked = (await worker.ListAsync()).ShouldHaveSingleItem();
        parked.Status.ShouldBe(RecoveryStatus.Quarantined);
        parked.ErrorCode.ShouldBe("handler_missing");

        projection.Error = null;
        var restored = original.GetRequiredService<RecoveryDispatcher>();
        await restored.ResumeAsync(parked.Key, parked.Revision, "repair", "Restored handler");
        (await restored.DrainAsync()).ShouldBe(1);
        projection.Seen.ShouldHaveSingleItem().ShouldBe($"{id}:placed");
    }

    [Theory]
    [AutoData]
    public async Task ConflictingBodiesAndUnreadableImportsAreIsolatedAndNeverResumed(Guid id)
    {
        var store = new InMemoryRecoveryStore();
        var clock = new Clock();
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var endpoint = service.GetRequiredService<BrokerEndpoint>();
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        await worker.ProcessAsync(endpoint, Input());
        var original = (await worker.ListAsync()).Single();
        for (var i = 0; i < 2; i++)
        {
            await worker.ProcessAsync(endpoint, Input(body: JsonSerializer.SerializeToUtf8Bytes(new Order("different"))));
            await worker.ImportAsync(endpoint, null, id.ToString(), new byte[] { 1, 2, 3 });
        }
        (await worker.PreviewAsync(original.Key)).ShouldNotBeNull().Revision.ShouldBe(original.Revision);
        var keys = new HashSet<string>();
        string? after = null;
        for (var i = 0; i < 3; i++)
        {
            var record = (await worker.ListAsync(after, 1)).ShouldHaveSingleItem();
            keys.Add(record.Key).ShouldBeTrue();
            after = record.Key;
            if (record.Key == original.Key) continue;
            record.Status.ShouldBe(RecoveryStatus.Quarantined);
            record.BlockedReason.ShouldBeOneOf("identity_conflict", "unreadable");
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ResumeAsync(record.Key, record.Revision, "op", "ambiguous"));
        }
        (await worker.ListAsync(after)).ShouldBeEmpty();
        await using var foreign = Build(store, clock, projection, "urn:other");
        (await foreign.GetRequiredService<RecoveryDispatcher>().ListAsync()).ShouldBeEmpty();
        projection.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnActiveHandlerCanOnlyCommitWhileItsHeartbeatOwnsTheLease(bool renew)
    {
        var clock = new HeartbeatClock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        await worker.ProcessAsync(service.GetRequiredService<BrokerEndpoint>(), Input());
        clock.Advance(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        projection.OnDelivery = token =>
        {
            token.Register(() => cancelled.TrySetResult());
            return release.Task;
        };
        var drain = worker.DrainAsync();
        try
        {
            var first = (await worker.ListAsync()).Single();
            first.Status.ShouldBe(RecoveryStatus.Leased);
            clock.Advance(renew ? 7 : 21);
            clock.Tick();
            await (renew ? clock.Renewed.Task : cancelled.Task).WaitAsync(TimeSpan.FromSeconds(5));
            if (renew)
            {
                clock.Advance(14);
                (await worker.ListAsync()).Single().Revision.ShouldNotBe(first.Revision);
                (await worker.DrainAsync()).ShouldBe(0);
                cancelled.Task.IsCompleted.ShouldBeFalse();
            }
        }
        finally
        {
            release.TrySetResult();
            await drain;
        }
        var final = (await worker.ListAsync()).Single();
        final.Status.ShouldBe(renew ? RecoveryStatus.Completed : RecoveryStatus.Leased);
        final.Attempts.ShouldBe(renew ? 1 : 0);
    }

    private sealed class HeartbeatClock : Clock
    {
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action Tick { get; private set; } = null!;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Tick is not null) Renewed.TrySetResult();
            Tick = () => callback(state);
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [Theory]
    [AutoData]
    public async Task AWorkerLosingItsLeaseCannotOverwriteTheNewOwnersCheckpoint(Guid id)
    {
        var projection = new Projection();
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        await using var service = Build(store, clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        await worker.ProcessAsync(service.GetRequiredService<BrokerEndpoint>(), Input(id.ToString()));
        clock.Advance(1);
        projection.OnDelivery = async _ =>
        {
            clock.Advance(21);
            projection.OnDelivery = null;
            projection.Error = null;
            (await worker.DrainAsync()).ShouldBe(1);
            throw new IOException("Late lease owner");
        };
        await worker.DrainAsync();
        var done = (await worker.ListAsync()).ShouldHaveSingleItem();
        done.Status.ShouldBe(RecoveryStatus.Completed);
        done.Interruptions.ShouldBe(1);
        projection.Seen.ShouldHaveSingleItem();
    }

    [Theory]
    [AutoData]
    public async Task AWorkerWithASmallerBudgetCannotStartAnExtraAttempt(Guid id)
    {
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var first = service.GetRequiredService<RecoveryDispatcher>();
        await first.ProcessAsync(service.GetRequiredService<BrokerEndpoint>(), Input(id.ToString()));
        clock.Advance(1);
        (await first.DrainAsync()).ShouldBe(1);
        (await first.ListAsync()).Single().Attempts.ShouldBe(1);
        await using var replacement = Build(store, clock, projection, retry: false, configure: policy => policy.MaxAttempts = 1);
        var worker = replacement.GetRequiredService<RecoveryDispatcher>();
        clock.Advance(2);
        (await worker.DrainAsync()).ShouldBe(1);
        projection.Calls.ShouldBe(2);
        var parked = (await worker.ListAsync()).ShouldHaveSingleItem();
        parked.Status.ShouldBe(RecoveryStatus.Quarantined);
        parked.ErrorCode.ShouldBe("attempt_limit");
        parked.TotalAttempts.ShouldBe(1);
    }

    [Theory]
    [AutoData]
    public async Task ImportWithoutAnIdentityPreservesTheOpaqueReference(Guid id)
    {
        await using var service = Build(new InMemoryRecoveryStore(), new Clock(), new Projection());
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        var endpoint = service.GetRequiredService<BrokerEndpoint>();
        var input = Input(string.Empty);
        await worker.ImportAsync(endpoint, input, id.ToString(), input.Data);
        await worker.ImportAsync(endpoint, null, id.ToString(), input.Data);
        var parked = (await worker.ListAsync()).ShouldHaveSingleItem();
        parked.BlockedReason.ShouldBe("unreadable");
        parked.CanResume.ShouldBeFalse();
        parked.Reference.ShouldBe(SavedDelivery.Hash("reference:v1", id.ToString()));
        parked.BodyDigest.ShouldBe(SavedDelivery.Digest(input.Data));
    }

    [Theory]
    [AutoData]
    public async Task TheAgeLimitBoundsInterruptedAttemptsEvenAfterAWorkerRestart(Guid id)
    {
        var projection = new Projection();
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        await using var service = Build(store, clock, projection, retry: false,
            configure: options => options.MaxAge = TimeSpan.FromSeconds(10));
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        await worker.ProcessAsync(service.GetRequiredService<BrokerEndpoint>(), Input(id.ToString()));
        clock.Advance(1);
        using var shutdown = new CancellationTokenSource();
        projection.OnDelivery = token =>
        {
            shutdown.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => worker.DrainAsync(shutdown.Token));
        clock.Advance(21);
        await worker.DrainAsync();
        var expired = (await worker.ListAsync()).Single();
        expired.Status.ShouldBe(RecoveryStatus.Quarantined);
        expired.Interruptions.ShouldBe(1);
        expired.ErrorCode.ShouldBe("age_limit");
        projection.Calls.ShouldBe(2);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("invalid UTF-16")]
    public async Task AnUnreadableDocumentRemainsVisibleWithoutBlockingTheNextDelivery(string invalid)
    {
        if (invalid == "invalid UTF-16") invalid = "\uD800";
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        var row = new RecoveryRow(Messaging.DeliveryIdentity.ConsumerKey("urn:shop"), "bad", "original",
            RecoveryStatus.Pending, 0, invalid);
        (await store.TryWriteAsync(row, null, null, default)).ShouldBeTrue();
        await worker.ProcessAsync(service.GetRequiredService<BrokerEndpoint>(), Input());
        projection.Error = null;
        clock.Advance(1);
        await worker.DrainAsync();
        projection.Seen.ShouldHaveSingleItem();
        (await worker.ListAsync()).Count.ShouldBe(2);
        var parked = (await worker.PreviewAsync("bad")).ShouldNotBeNull();
        parked.Status.ShouldBe(RecoveryStatus.Quarantined);
        parked.BlockedReason.ShouldBe("invalid_record");
        parked.CanResume.ShouldBeFalse();
        (await store.FindAsync(row.Owner, "bad", default)).ShouldNotBeNull().Document.ShouldBe(invalid);
    }

    [Theory]
    [InlineData("fence")]
    [InlineData("status")]
    [InlineData("timestamp")]
    public async Task CorruptMetadataCannotConfirmAHandoffOrStopAHealthyDelivery(string damage)
    {
        var clock = new Clock();
        var store = new InMemoryRecoveryStore();
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        var endpoint = service.GetRequiredService<BrokerEndpoint>();
        await worker.ProcessAsync(endpoint, Input("broken"));
        var key = (await worker.ListAsync()).Single().Key;
        var owner = Messaging.DeliveryIdentity.ConsumerKey("urn:shop");
        var row = (await store.FindAsync(owner, key, default)).ShouldNotBeNull();
        var document = SavedDelivery.Read(row);
        if (damage == "fence") document.Fence = long.MaxValue;
        var corrupt = document.Row(damage == "status" ? (RecoveryStatus)99 : row.Status,
            damage == "timestamp" ? long.MaxValue : row.AvailableAt);
        (await store.TryWriteAsync(corrupt, row.Revision, null, default)).ShouldBeTrue();

        await Assert.ThrowsAsync<JsonException>(() => worker.ProcessAsync(endpoint, Input("broken")));
        await worker.ProcessAsync(endpoint, Input("healthy"));
        projection.Error = null;
        clock.Advance(1);
        await worker.DrainAsync();
        projection.Seen.ShouldHaveSingleItem().ShouldBe("healthy:placed");
        (await worker.ListAsync()).Single(x => x.Key == key).BlockedReason.ShouldBe("invalid_record");
    }

    [Theory]
    [AutoData]
    public async Task AStoreReturningAnotherConsumersRecordCannotConfirmOrResumeIt(Guid id)
    {
        var store = new InterruptedStore(true);
        var clock = new Clock();
        var projection = new Projection();
        await using var first = Build(store, clock, projection, retry: false);
        var original = first.GetRequiredService<RecoveryDispatcher>();
        var envelope = Input(id.ToString());
        await Assert.ThrowsAsync<IOException>(() => original.ImportAsync(
            first.GetRequiredService<BrokerEndpoint>(), envelope, "original", envelope.Data));
        var row = (await original.ListAsync()).Single();
        store.Misdirected = await store.FindAsync(Messaging.DeliveryIdentity.ConsumerKey("urn:shop"), row.Key, default);
        await using var second = Build(store, clock, projection, "urn:another");
        var worker = second.GetRequiredService<RecoveryDispatcher>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.ProcessAsync(second.GetRequiredService<BrokerEndpoint>(), envelope));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.PreviewAsync(row.Key));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ResumeAsync(row.Key, row.Revision, "op", "test"));
        store.Misdirected = null;
        (await original.ListAsync()).Single().Revision.ShouldBe(row.Revision);
    }

    [Theory]
    [AutoData]
    public async Task AClaimThatExpiresBeforeReturningCannotStartTheHandler(Guid id)
    {
        var clock = new Clock();
        var store = new InterruptedStore(true) { DelayLease = () => clock.Advance(21) };
        var projection = new Projection();
        await using var service = Build(store, clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        var endpoint = service.GetRequiredService<BrokerEndpoint>();
        await Assert.ThrowsAsync<IOException>(() => worker.ProcessAsync(endpoint, Input(id.ToString())));
        clock.Advance(1);
        projection.Error = null;
        (await worker.DrainAsync()).ShouldBe(1);
        projection.Calls.ShouldBe(1);
        store.DelayLease = null;
        (await worker.DrainAsync()).ShouldBe(1);
        projection.Seen.ShouldHaveSingleItem();
        (await worker.ListAsync()).Single().Interruptions.ShouldBe(1);
    }

    [Theory]
    [AutoData]
    public async Task ADependencyTimeoutConsumesTheBudgetWithoutCancellingTheSweep(Guid id)
    {
        var clock = new Clock();
        var projection = new Projection();
        await using var service = Build(new InMemoryRecoveryStore(), clock, projection, retry: false);
        var worker = service.GetRequiredService<RecoveryDispatcher>();
        var endpoint = service.GetRequiredService<BrokerEndpoint>();
        await worker.ProcessAsync(endpoint, Input(id.ToString()));
        await worker.ProcessAsync(endpoint, Input("other"));
        projection.Error = new TaskCanceledException("Dependency timed out");
        clock.Advance(1);
        (await worker.DrainAsync()).ShouldBe(2);
        clock.Advance(2);
        (await worker.DrainAsync()).ShouldBe(2);
        (await worker.ListAsync()).All(x => x.Status == RecoveryStatus.Quarantined && x.Attempts == 2).ShouldBeTrue();
    }

    [Theory]
    [InlineData("MaxAttempts")]
    [InlineData("InitialDelay")]
    [InlineData("JitterRatio")]
    [InlineData("BatchSize")]
    [InlineData("LeaseDuration")]
    [InlineData("Retention")]
    public void InvalidBudgetsFailAtRegistration(string setting)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            Build(new InMemoryRecoveryStore(), new Clock(), new Projection(), configure: options =>
            {
                switch (setting)
                {
                    case "MaxAttempts": options.MaxAttempts = 0; break;
                    case "InitialDelay": options.InitialDelay = TimeSpan.Zero; break;
                    case "JitterRatio": options.JitterRatio = 2; break;
                    case "BatchSize": options.BatchSize = 0; break;
                    case "LeaseDuration": options.LeaseDuration = TimeSpan.Zero; break;
                    case "Retention": options.Retention = TimeSpan.Zero; break;
                }
            }));
        error.ParamName.ShouldBe(setting);
    }

    [Theory]
    [AutoData]
    public async Task AVolatileStoreCannotSettleRealDeliveriesAndEndpointIdsMustBeUnique(Guid id)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri($"urn:test:{id}");
            routes.UseRecovery(options => options.UseStore(new InMemoryRecoveryStore()));
        });
        await using var bad = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => bad.GetRequiredService<IBrokerRecovery>());
        await using var duplicate = Build(new InMemoryRecoveryStore(), new Clock(), new Projection(), registerTwice: true);
        Assert.Throws<ArgumentException>(() => duplicate.GetRequiredService<IBrokerRecovery>());
    }

    public sealed class HandoffFixture : IAsyncDisposable
    {
        private readonly Projection _projection = new();
        private ServiceProvider _services = null!;
        private RecoveryDispatcher Worker => _services.GetRequiredService<RecoveryDispatcher>();
        private BrokerEndpoint Endpoint => _services.GetRequiredService<BrokerEndpoint>();
        private Exception? _failure;

        public void GivenAStoreThatFailsOnce(bool committed) =>
            _services = Build(new InterruptedStore(committed), new Clock(), _projection, retry: false);

        public async Task WhenTheHandoffIsInterrupted() =>
            _failure = await Record.ExceptionAsync(() => Worker.ProcessAsync(Endpoint, Input()));

        public async Task ThenRedeliveryLeavesJustOnePendingCopy(bool committed)
        {
            _failure.ShouldBeOfType<IOException>();
            (await Worker.ListAsync()).Count.ShouldBe(committed ? 1 : 0);
            (await Worker.ProcessAsync(Endpoint, Input())).IsHandled.ShouldBeTrue();
            _projection.Calls.ShouldBe(committed ? 1 : 2);
            (await Worker.ListAsync()).ShouldHaveSingleItem().Attempts.ShouldBe(0);
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }

    [Theory]
    [AutoData]
    public async Task ACustomStoreWithoutAnEndpointIndexCannotFallBackToScanning(Guid id)
    {
        await using var host = Build(new InterruptedStore(false), new Clock(), new Projection(), source: $"urn:test:{id:N}");
        var worker = host.GetRequiredService<RecoveryDispatcher>();
        var endpoint = host.GetRequiredService<BrokerEndpoint>();
        (await Assert.ThrowsAsync<NotSupportedException>(() => worker.ListQuarantinePageAsync(endpoint.Id)))
            .Message.ShouldContain(nameof(IRecoveryEndpointQuery));
        (await worker.PreviewEndpointAsync(endpoint.Id, new string('A', 64))).ShouldBeNull();
    }

    private sealed class InterruptedStore(bool committed) : IRecoveryStore
    {
        private readonly InMemoryRecoveryStore _memory = new();
        private bool _interrupt = true;
        public Action? DelayLease { get; set; }
        public bool IsDurable => true;
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;

        public async Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? cutoff, CancellationToken token)
        {
            if (!_interrupt)
            {
                var updated = await _memory.TryWriteAsync(row, expectedRevision, cutoff, token);
                if (updated && row.Status == RecoveryStatus.Leased) DelayLease?.Invoke();
                return updated;
            }
            _interrupt = false;
            if (committed) await _memory.TryWriteAsync(row, expectedRevision, cutoff, token);
            throw new IOException("The application lost the handoff result.");
        }
        public RecoveryRow? Misdirected { get; set; }
        public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token) =>
            Misdirected is null ? _memory.FindAsync(owner, key, token) : Task.FromResult<RecoveryRow?>(Misdirected);
        public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after, int limit, CancellationToken token) =>
            _memory.ScanAsync(owner, scan, now, after, limit, token);
        public Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token) =>
            _memory.TryPurgeAsync(owner, key, revision, now, token);
    }
}
