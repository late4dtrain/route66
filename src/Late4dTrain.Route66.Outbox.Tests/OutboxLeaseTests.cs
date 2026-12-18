using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxLeaseTests
{
    public enum Interruption { BeforePublish, ExpiredResponse, LostRenewal, StalledRenewal, StopDuringRenewal, Timeout, BeforeCheckpoint, AfterCheckpoint }

    [Theory]
    [AutoData]
    public async Task AnActivePublisherKeepsTheLeasePastItsOriginalExpiry(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoWorkersAndABlockedSecondItem(null))
                .When(_ => scenario.WhenTheSecondWorkerSweepsAfterTheOriginalExpiry())
                .Then(_ => scenario.ThenOnlyTheUnrelatedBatchWasAvailable())
                .And(_ => scenario.AndTheOriginalWorkerCompletesTheWholeBatch())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(Interruption.BeforePublish)]
    [InlineAutoData(Interruption.ExpiredResponse)]
    [InlineAutoData(Interruption.LostRenewal)]
    [InlineAutoData(Interruption.StalledRenewal)]
    [InlineAutoData(Interruption.StopDuringRenewal)]
    [InlineAutoData(Interruption.Timeout)]
    [InlineAutoData(Interruption.BeforeCheckpoint)]
    [InlineAutoData(Interruption.AfterCheckpoint)]
    public async Task UncertainProgressSurvivesLossOfTheOriginalWorker(Interruption interruption, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenTwoWorkersAndABlockedSecondItem(interruption))
                .When(_ => scenario.WhenTheWorkerIsInterrupted(interruption))
                .Then(_ => scenario.ThenOnlyUnresolvedWorkIsQuarantined(interruption))
                .And(_ => scenario.AndLateResultsNeverOverwriteTheReplacement(interruption))
                .BDDfy();
        }
    }

    [MessageType("outbox.lease.checked")]
    public sealed record Notice(string Name) : IEvent;

    public sealed class Scenario : IEventHandler<Notice>, IAsyncDisposable
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Lease = TimeSpan.FromSeconds(9);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly LeaseClock _clock = new();
        private readonly List<string> _effects = new();
        private ControlledStore _store = null!;
        private Task<int> _draining = null!;
        private ServiceProvider _first = null!;
        private ServiceProvider _second = null!;
        private OutboxDispatcher Replica => _second.GetRequiredService<OutboxDispatcher>();
        private OutboxRecovery Recovery => _second.GetRequiredService<OutboxRecovery>();

        public async Task GivenTwoWorkersAndABlockedSecondItem(Interruption? interruption)
        {
            _store = new ControlledStore(_clock, interruption);
            _first = Build(_store);
            _second = Build(_store.Inner);
            await SeedAsync("1", "A", "B", "C");
            await SeedAsync("2", "Z");
            _draining = _first.GetRequiredService<OutboxDispatcher>().DrainAsync(_store.Stop.Token);
            if (interruption is not (Interruption.BeforePublish or Interruption.ExpiredResponse)) await _entered.Task.WaitAsync(Limit);

            ServiceProvider Build(IOutboxStore store)
            {
                var services = new ServiceCollection();
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<IEventHandler<Notice>>(this);
                services.AddRoute66(routes =>
                {
                    routes.Source = new Uri("urn:test:lease");
                    routes.UseDirect(d => d.Publish<Notice>());
                    routes.UseOutbox(options =>
                    {
                        options.ProducerOnly = true;
                        options.UseStore(store);
                        options.MaxDeliveryAttempts = interruption is Interruption.Timeout or Interruption.LostRenewal ? 2 : 1;
                        if (interruption == Interruption.Timeout) options.MaxDeliveryAge = TimeSpan.FromSeconds(2);
                        if (interruption == Interruption.LostRenewal)
                        {
                            options.MaxDeliveryAge = TimeSpan.FromSeconds(20);
                            options.RetryDelay = TimeSpan.FromSeconds(30);
                        }
                        options.LeaseDuration = Lease;
                        options.DeliveryTimeout = TimeSpan.FromSeconds(interruption == Interruption.Timeout ? 2 : 30);
                    });
                });
                return services.BuildServiceProvider(validateScopes: true);
            }
        }

        private async Task SeedAsync(string id, params string[] names)
        {
            using var timeout = new CancellationTokenSource(Limit);
            await using var tx = (await _store.Inner.BeginAsync(Replica.Owner, id, timeout.Token)).ShouldNotBeNull();
            await tx.CommitAsync(JsonSerializer.Serialize(names.Select(name => new StoredMessage
            {
                Id = name,
                Kind = "event",
                Contract = "outbox.lease.checked",
                CorrelationId = "order",
                CreatedAt = _clock.GetUtcNow(),
                Data = JsonSerializer.SerializeToElement(new Notice(name))
            })), null, [], timeout.Token);
        }

        public async Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            _effects.Add(context.MessageId);
            if (context.Message.Name != "B") return;
            using var signal = token.Register(() => _cancelled.TrySetResult());
            _entered.TrySetResult();
            await _release.Task; // Deliberately ignore cancellation so a late result can arrive.
        }

        public async Task WhenTheSecondWorkerSweepsAfterTheOriginalExpiry()
        {
            _clock.Advance(TimeSpan.FromSeconds(3));
            await _store.Renewed.Task.WaitAsync(Limit);
            _store.AttemptWrites.ShouldBe(2);
            _store.HeartbeatWrites.ShouldBe(1);
            _clock.Advance(TimeSpan.FromSeconds(6));
            (await Replica.DrainAsync()).ShouldBe(1);
        }

        public async Task ThenOnlyTheUnrelatedBatchWasAvailable()
        {
            _effects.ShouldBe(new[] { "A", "B", "Z" });
            (await Recovery.ListAsync()).ShouldBeEmpty();
            _draining.IsCompleted.ShouldBeFalse();
        }

        public async Task AndTheOriginalWorkerCompletesTheWholeBatch()
        {
            _release.TrySetResult();
            (await _draining.WaitAsync(Limit)).ShouldBe(1);
            _effects.ShouldBe(new[] { "A", "B", "Z", "C" });
            (await Replica.DrainAsync()).ShouldBe(0);
        }

        public async Task WhenTheWorkerIsInterrupted(Interruption interruption)
        {
            if (interruption is Interruption.BeforeCheckpoint or Interruption.AfterCheckpoint)
                _release.TrySetResult();
            else if (interruption is not (Interruption.BeforePublish or Interruption.ExpiredResponse))
                _clock.Advance(TimeSpan.FromSeconds(interruption == Interruption.Timeout ? 2 : 3));

            if (interruption == Interruption.StalledRenewal)
            {
                // The store never answers. The last confirmed lease expires well before the send budget.
                await _store.Renewed.Task.WaitAsync(Limit);
                _clock.Advance(TimeSpan.FromSeconds(6));
            }
            if (interruption == Interruption.StopDuringRenewal)
            {
                var error = await Assert.ThrowsAsync<OperationCanceledException>(() => _draining.WaitAsync(Limit));
                error.CancellationToken.ShouldBe(_store.Stop.Token);
            }
            else
                (await _draining.WaitAsync(Limit)).ShouldBe(interruption is Interruption.ExpiredResponse or Interruption.StalledRenewal ? 3 : 2);
            if (interruption is Interruption.StopDuringRenewal or Interruption.LostRenewal or Interruption.StalledRenewal or Interruption.Timeout)
                await _cancelled.Task.WaitAsync(Limit);
        }

        public async Task ThenOnlyUnresolvedWorkIsQuarantined(Interruption interruption)
        {
            _clock.Advance(Lease);
            await Replica.DrainAsync();
            (await Replica.DrainAsync()).ShouldBe(0);
            if (interruption == Interruption.LostRenewal)
            {
                // The retry window expires during backoff. The original delivery
                // still requires reconciliation, even though no retry occurred.
                var pending = (await Recovery.PreviewAsync("1")).ShouldNotBeNull();
                pending.Quarantined.ShouldBeFalse();
                pending.Reason.ShouldBe("delivery_unknown");
                _clock.Advance(TimeSpan.FromSeconds(30));
                (await Replica.DrainAsync()).ShouldBe(1);
            }
            _effects.Count(id => id == "Z").ShouldBe(1);
            if (interruption == Interruption.AfterCheckpoint)
            {
                (await Recovery.ListAsync()).ShouldBeEmpty();
                _effects.Last().ShouldBe("C");
                return;
            }
            var failure = (await Recovery.ListAsync()).ShouldHaveSingleItem();
            failure.NextIndex.ShouldBe(1);
            failure.MessageId.ShouldBe("B");
            failure.TotalFailures.ShouldBe(1);
            failure.Reason.ShouldBe("delivery_unknown");
            if (interruption == Interruption.Timeout)
                (failure.LastFailedAt - failure.FirstFailedAt).ShouldBe(TimeSpan.FromSeconds(2));
            _effects.ShouldNotContain("C");
        }

        public async Task AndLateResultsNeverOverwriteTheReplacement(Interruption interruption)
        {
            _release.TrySetResult();
            _clock.Advance(Lease);
            (await Replica.DrainAsync()).ShouldBe(0);
            _effects.Count(id => id == "A").ShouldBe(1);
            _effects.Count(id => id == "B").ShouldBe(interruption is Interruption.BeforePublish or Interruption.ExpiredResponse ? 0 : 1);
            if (interruption == Interruption.AfterCheckpoint) return;
            var item = (await Recovery.ListAsync()).ShouldHaveSingleItem();
            (await Recovery.ResumeAsync(item.Id, item.Revision, Guid.NewGuid(), "outcome reconciled")).ShouldBeTrue();
            (await Replica.DrainAsync()).ShouldBe(1);
            _effects.TakeLast(2).ShouldBe(new[] { "B", "C" });
            (await Recovery.ListAsync()).ShouldBeEmpty();
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            _store.Stop.Dispose();
            if (_first is not null) await _first.DisposeAsync();
            if (_second is not null) await _second.DisposeAsync();
        }
    }

    private sealed class LeaseClock : FakeTimeProvider
    {
        public TaskCompletionSource? NextTimer { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            NextTimer?.TrySetResult();
            return timer;
        }
    }

    private sealed class ControlledStore(LeaseClock clock, Interruption? interruption) : IOutboxLeaseStore, IOutboxRecoveryStore
    {
        public InMemoryOutboxStore Inner { get; } = new(clock);
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AttemptWrites { get; private set; }
        public int HeartbeatWrites { get; private set; }

        public async Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan duration, string? attempt, CancellationToken token)
        {
            if (cursor == 1 && attempt is null && interruption == Interruption.StalledRenewal)
            {
                Renewed.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            var result = await Inner.TryRenewAsync(batch, cursor, duration, attempt, token);
            if (attempt is null) HeartbeatWrites++;
            else AttemptWrites++;
            if (cursor == 1 && attempt is not null && interruption == Interruption.BeforePublish) throw new IOException();
            if (cursor == 1 && attempt is not null && interruption == Interruption.ExpiredResponse) clock.Advance(duration);
            if (cursor == 1 && attempt is null)
            {
                // Advance past the original expiry only after the worker has processed
                // this acknowledgement and scheduled its next pulse.
                clock.NextTimer = Renewed;
                if (interruption == Interruption.LostRenewal) throw new IOException();
                if (interruption == Interruption.StopDuringRenewal)
                {
                    Stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
            }
            return result;
        }

        public async Task<bool> AdvanceAsync(OutboxBatch batch, int next, bool done, CancellationToken token)
        {
            if (next == 2 && interruption == Interruption.BeforeCheckpoint) return false;
            var result = await Inner.AdvanceAsync(batch, next, done, token);
            if (next == 2 && interruption == Interruption.AfterCheckpoint) throw new IOException();
            return result;
        }

        public Task InitializeAsync(CancellationToken ct) => Inner.InitializeAsync(ct);
        public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken ct) => Inner.BeginAsync(owner, id, ct);
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan lease, CancellationToken ct) => Inner.ClaimAsync(owner, id, lease, ct);
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken ct) => Inner.DeferAsync(batch, delay, ct);
        public Task<int> PurgeAsync(string owner, TimeSpan age, int count, CancellationToken ct) => Inner.PurgeAsync(owner, age, count, ct);
        public Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string data, Guid? revision, TimeSpan delay, CancellationToken ct) =>
            Inner.TryFailAsync(batch, cursor, data, revision, delay, ct);
        public Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? after, int count, CancellationToken ct) =>
            Inner.ListQuarantinedAsync(owner, after, count, ct);
        public Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken ct) => Inner.FindRecoveryAsync(owner, id, ct);
        public Task<bool> TryResumeAsync(string owner, string id, Guid revision, string data, CancellationToken ct) =>
            Inner.TryResumeAsync(owner, id, revision, data, ct);
    }
}
