using System.Text.Json.Nodes;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class ProducerCommitTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ThrowingListenerCannotChangeCommitOutcome(bool confirmed, Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAStoreThatLosesTheCommitResponse(confirmed);
            using var listener = new Testing.ThrowingMeterListener(scenario.Metrics, "route66.outbox.operations");
            await scenario.WhenTheProducerPublishes();
            scenario.ThenVerificationHappensAfterDisposal(confirmed, checkMetrics: false);
            await scenario.AndRetryNeverRepeatsTheCommittedWork(checkMetrics: false);
            listener.ThenTheListenerRan();
        }
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task OnlyTheExactCommitCanResolveAnInterruptedResponse(bool confirmed, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAStoreThatLosesTheCommitResponse(confirmed))
                .When(_ => scenario.WhenTheProducerPublishes())
                .Then(_ => scenario.ThenVerificationHappensAfterDisposal(confirmed))
                .And(_ => scenario.AndRetryNeverRepeatsTheCommittedWork())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("{")]
    [InlineAutoData("{}")]
    public async Task UnreadableOperationCannotConfirmALostResponse(string corrupt, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAStoreThatLosesTheCommitResponse(true))
                .And(_ => scenario.AndAnUnreadableLedger(corrupt))
                .When(_ => scenario.WhenTheProducerPublishes())
                .Then(_ => scenario.ThenVerificationHappensAfterDisposal(false))
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("duplicate-id")]
    [InlineAutoData("invalid-id")]
    public async Task InvalidStoredIdentitiesCannotBeReturnedAsACommittedResult(string field, Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAStoreThatLosesTheCommitResponse(true);
            await scenario.WhenTheProducerPublishes();
            scenario.ThenVerificationHappensAfterDisposal(true);
            scenario.AndTheReadBackResultChanges(field);
            await Assert.ThrowsAsync<ProducerCommitIndeterminateException>(() => scenario.Producer.FindAsync("order", "request"));
            await Assert.ThrowsAsync<ProducerCommitIndeterminateException>(() =>
                scenario.Producer.ExecuteAsync("order", "request", scenario.PublishAsync));
            scenario.Attempts.ShouldBe(1);
        }
    }

    [Theory]
    [InlineAutoData("MessageIds")]
    [InlineAutoData("Schedules")]
    public async Task AChangedResultCannotConfirmTheOriginalCommit(string field, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAStoreThatLosesTheCommitResponse(true))
                .And(_ => scenario.AndTheReadBackResultChanges(field))
                .When(_ => scenario.WhenTheProducerPublishes())
                .Then(_ => scenario.ThenVerificationHappensAfterDisposal(false))
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ConcurrentRequestsReserveBeforeCallingTheProducer(Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAStoreThatLosesTheCommitResponse(true))
                .When(_ => scenario.WhenTwoRequestsCompete())
                .Then(_ => scenario.ThenOneOperationWasCommitted())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("", "request")]
    [InlineAutoData("order", " ")]
    public async Task InvalidInputCannotReserveTheOperation(string key, string fingerprint, Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAStoreThatLosesTheCommitResponse(true);
            await Assert.ThrowsAsync<ArgumentException>(() => scenario.Producer.ExecuteAsync(key, fingerprint, scenario.PublishAsync));
            scenario.Attempts.ShouldBe(0);
        }
    }

    [Theory]
    [AutoData]
    public async Task AStoreWithoutStagingSupportCannotStartTheBusinessCallback(Scenario scenario)
    {
        await using (scenario)
        {
            scenario.GivenAStoreThatLosesTheCommitResponse(true);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scenario.Producer.StageInTransactionAsync(new object(), "order", "request", scenario.PublishAsync));
            scenario.Attempts.ShouldBe(0);
        }
    }

    public sealed record Submitted : IEvent;

    public sealed class Scenario : IAsyncDisposable, IEventHandler<Submitted>
    {
        private readonly InterruptedStore _store = new();
        private ServiceProvider _services = null!;
        private MetricCollector<long> _metrics = null!;
        private Exception? _error;
        private ProducerResult? _result;
        private ProducerResult? _duplicate;
        private readonly List<string> _delivered = new();
        public int Attempts { get; private set; }
        internal IProducerOutbox Producer => _services.GetRequiredService<IProducerOutbox>();
        internal Route66Metrics Metrics => _services.GetRequiredService<Route66Metrics>();

        public void GivenAStoreThatLosesTheCommitResponse(bool confirmed)
        {
            _store.Confirm = confirmed;
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Submitted>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct => direct.Publish<Submitted>());
                routes.UseOutbox(options =>
                {
                    options.ProducerOnly = true;
                    options.UseStore(_store);
                });
            });
            _services = services.BuildServiceProvider(validateScopes: true);
            _metrics = new MetricCollector<long>(_services.GetRequiredService<Route66Metrics>().Meter, "route66.outbox.operations");
        }

        public void AndAnUnreadableLedger(string value) => _store.Corrupt = value;

        public void AndTheReadBackResultChanges(string field) => _store.Change = field;

        internal Task PublishAsync(IOutboxWriter writer, CancellationToken token)
        {
            Attempts++;
            return writer.PublishAsync(new Submitted(), token);
        }

        public async Task WhenTheProducerPublishes() =>
            _error = await Record.ExceptionAsync(async () => _result = await Producer.ExecuteAsync("order", "request", PublishAsync));

        public void ThenVerificationHappensAfterDisposal(bool confirmed) => ThenVerificationHappensAfterDisposal(confirmed, true);

        public void ThenVerificationHappensAfterDisposal(bool confirmed, bool checkMetrics)
        {
            Attempts.ShouldBe(1);
            _store.ReadBeforeDisposal.ShouldBeFalse();
            if (confirmed)
            {
                _error.ShouldBeNull();
                _result.ShouldNotBeNull().Status.ShouldBe(ProducerStatus.Committed);
                _delivered.ShouldBe(_result!.MessageIds);
            }
            else
            {
                _error.ShouldBeOfType<ProducerCommitIndeterminateException>();
                _delivered.ShouldBeEmpty();
            }
            if (!checkMetrics) return;
            var sample = _metrics.GetMeasurementSnapshot().ShouldHaveSingleItem();
            sample.Tags.Count.ShouldBe(1);
            sample.Tags["route66.outcome"].ShouldBe(confirmed ? "committed" : "indeterminate");
        }

        public Task AndRetryNeverRepeatsTheCommittedWork() => AndRetryNeverRepeatsTheCommittedWork(true);

        public async Task AndRetryNeverRepeatsTheCommittedWork(bool checkMetrics)
        {
            _store.Confirm = true;
            _duplicate = await Producer.ExecuteAsync("order", "request", PublishAsync);
            _duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
            Attempts.ShouldBe(1);
            await _services.GetRequiredService<OutboxDispatcher>().DrainAsync();
            _delivered.ShouldBe(_duplicate.MessageIds);
            await Assert.ThrowsAsync<ProducerConflictException>(() => Producer.ExecuteAsync("order", "other", PublishAsync));
            if (!checkMetrics) return;
            _metrics.GetMeasurementSnapshot().Select(m => m.Tags["route66.outcome"]).Skip(1)
                .ShouldBe(new object[] { "duplicate", "conflict" });
        }

        public async Task WhenTwoRequestsCompete()
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Producer.ExecuteAsync("order", "request", async (writer, ct) =>
            {
                await PublishAsync(writer, ct);
                entered.SetResult();
                await release.Task;
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = Producer.ExecuteAsync("order", "request", PublishAsync);
            second.IsCompleted.ShouldBeFalse();
            release.SetResult();
            _result = await first;
            _duplicate = await second;
        }

        public void ThenOneOperationWasCommitted()
        {
            Attempts.ShouldBe(1);
            _result!.Status.ShouldBe(ProducerStatus.Committed);
            _duplicate!.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
            _duplicate.MessageIds.ShouldBe(_result.MessageIds);
            _delivered.ShouldBe(_result.MessageIds);
        }

        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken cancellationToken)
        {
            _delivered.Add(context.MessageId);
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            _metrics?.Dispose();
            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
    }

    private sealed class InterruptedStore : IProducerOutboxStore
    {
        private readonly InMemoryOutboxStore _inner = new();
        private bool _disposed;
        public bool Confirm { get; set; }
        public string? Corrupt { get; set; }
        public string? Change { get; set; }
        public bool ReadBeforeDisposal { get; private set; }

        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);

        public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
            await _inner.BeginAsync(owner, id, token) is { } tx ? new InterruptedCommit(this, tx) : null;

        public async Task<string?> FindOperationAsync(string owner, string id, CancellationToken token)
        {
            ReadBeforeDisposal |= !_disposed;
            if (Corrupt is not null)
            {
                return Corrupt;
            }
            var stored = Confirm ? await _inner.FindOperationAsync(owner, id, token) : throw new IOException("Reader unavailable");
            if (Change is null || stored is null)
            {
                return stored;
            }
            var operation = JsonNode.Parse(stored)!;
            operation[Change is "duplicate-id" or "invalid-id" ? "MessageIds" : Change] = Change switch
            {
                "Schedules" => new JsonArray(new JsonObject { ["Id"] = new string('A', 64) }),
                "duplicate-id" => new JsonArray("same", "same"),
                "invalid-id" => new JsonArray("first\nsecond"),
                _ => new JsonArray("different")
            };
            return operation.ToJsonString();
        }

        public Task<bool> CancelAsync(string owner, string id, CancellationToken token) => _inner.CancelAsync(owner, id, token);
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token) =>
            _inner.ClaimAsync(owner, id, leaseDuration, token);
        public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token) =>
            _inner.AdvanceAsync(batch, nextIndex, completed, token);
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) => _inner.DeferAsync(batch, delay, token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
            _inner.PurgeAsync(owner, retention, maxCount, token);

        private sealed class InterruptedCommit(InterruptedStore store, IOutboxTransaction transaction) : IOutboxTransaction
        {
            public Task<bool> CancelAsync(string id, CancellationToken token) => transaction.CancelAsync(id, token);

            public async Task CommitAsync(string? payload, string? operation, IReadOnlyList<OutboxSchedule> schedules, CancellationToken token)
            {
                await transaction.CommitAsync(payload, operation, schedules, token);
                throw new IOException("Commit reply lost");
            }

            public async ValueTask DisposeAsync()
            {
                await transaction.DisposeAsync();
                store._disposed = true;
            }
        }
    }
}
