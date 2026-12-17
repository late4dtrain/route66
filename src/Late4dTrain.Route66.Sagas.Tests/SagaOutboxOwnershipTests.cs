using System.Text.Json.Nodes;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaOutboxOwnershipTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task InMemoryBacklogAndResendUseTheSameHostClock(bool update, Guid key)
    {
        await using var scenario = new ClockScenario(key.ToString());
        this.Given(_ => scenario.GivenPendingWork(update))
            .When(_ => scenario.WhenTheResendDelayElapses())
            .Then(_ => scenario.ThenTheProbeAndWorkerAgree())
            .BDDfy();
    }

    private sealed class ClockScenario(string key) : TimeProvider, IAsyncDisposable
    {
        private readonly Sink _sink = new();
        private ServiceProvider _app = null!;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private DateTimeOffset _eligible;
        public override DateTimeOffset GetUtcNow() => _now;

        public async Task GivenPendingWork(bool update)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton<IEventHandler<Notice>>(_sink);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseDirect(direct => direct.Publish<Notice>());
                routes.UseSagas(options =>
                {
                    options.UseInMemoryStore();
                    options.UnsentMessageResendInterval = TimeSpan.FromSeconds(30);
                    options.Add<Workflow, State>().StartsWith<Start>(m => m.Key).Named("orders");
                });
            });
            _app = services.BuildServiceProvider();
            var store = _app.GetRequiredService<ISagaStateStore>();
            var version = await store.InsertAsync("orders", key, LocalRecord());
            if (update)
            {
                _now = _now.AddSeconds(20);
                await store.UpdateAsync("orders", key, LocalRecord(), version);
            }
            _eligible = _now.AddSeconds(30);
        }

        public async Task WhenTheResendDelayElapses()
        {
            _now = _eligible.AddSeconds(-1);
            (await SampleAsync()).Due.ShouldBe(0);
            (await SweepAsync(_app)).ShouldBe(0);
            _now = _eligible.AddSeconds(1);
        }

        public async Task ThenTheProbeAndWorkerAgree()
        {
            var sample = await SampleAsync();
            sample.Due.ShouldBe(1);
            sample.OldestDue.ShouldBe(_eligible);
            (await SweepAsync(_app)).ShouldBe(1);
            _sink.Attempts.ShouldHaveSingleItem().ShouldBe("ours");
            (await SampleAsync()).Due.ShouldBe(0);
        }

        private async Task<WorkSample> SampleAsync() =>
            (await _app.GetRequiredService<IWorkProbe>().ReadAsync(_now, default)).ShouldNotBeNull();

        public ValueTask DisposeAsync() => _app?.DisposeAsync() ?? default;
    }

    [Theory]
    [InlineData("urn:billing", "orders")]
    [InlineData("urn:orders", "billing")]
    [InlineData("urn:billing", "billing")]
    public async Task AnotherApplicationCannotDrainPendingEventsButAReplicaCan(string otherSource, string otherName)
    {
        var store = new InMemorySagaStateStore();
        var failed = new Sink { Fail = true };
        var delivered = new Sink();
        await using var original = Build(store, "urn:orders", "orders", failed);
        await using var other = Build(store, otherSource, otherName);
        await using var replica = Build(store, "urn:orders", "orders", delivered);

        await original.GetRequiredService<IEventRouter>().PublishAsync(new Start("1"));
        var pending = await store.FindAsync("orders", "1");
        pending!.State.ShouldBeNull();
        pending.UnsentMessages!.ShouldContain(failed.Attempts.Single(), Case.Sensitive);

        (await SweepAsync(other)).ShouldBe(0);
        (await store.FindAsync("orders", "1")).ShouldBeEquivalentTo(pending);

        if (otherName == "orders")
        {
            // An incoming message cannot flush another application's batch either.
            var publish = () => other.GetRequiredService<IEventRouter>().PublishAsync(new Start("1"));
            (await Should.ThrowAsync<InvalidOperationException>(publish)).Message.ShouldContain("different Route66 source");
            (await store.FindAsync("orders", "1")).ShouldBeEquivalentTo(pending);
        }

        (await SweepAsync(replica)).ShouldBe(1);
        delivered.Attempts.ShouldBe(failed.Attempts);
        (await store.FindAsync("orders", "1")).ShouldBeNull();
    }

    [Theory]
    [InlineData(false, "other")]
    [InlineData(false, "orders")]
    [InlineData(true, "other")]
    [InlineData(true, "orders")]
    public async Task AForeignBacklogCannotHideALaterOwnedRecord(bool customStore, string foreignName)
    {
        ISagaStateStore store = customStore ? new CustomStore() : new InMemorySagaStateStore();
        var delivered = new Sink();
        await using var provider = Build(store, "urn:orders", "orders", delivered);
        var settings = new SagaSettings(100, "urn:other", [foreignName]);
        for (var i = 0; i < 105; i++)
        {
            var history = new SagaHistory { InstanceId = $"foreign-{i}" };
            await store.InsertAsync(foreignName, i.ToString(), new SagaRecord(null, Pending(i.ToString()), history.Remember("start", settings)));
        }

        await store.InsertAsync("orders", "local", LocalRecord());
        (await SweepAsync(provider)).ShouldBe(1);
        delivered.Attempts.ShouldBe(new[] { "ours" });
        (await store.FindAsync("orders", "local")).ShouldBeNull();
        (await store.FindWithUnsentMessagesAsync(DateTimeOffset.MaxValue, 200)).Count.ShouldBe(105);
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public async Task UnreadableRecordsCannotStarveLaterMessagesOrBeOverwritten(bool futureBatch, bool manual, OwnershipFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenALocalMessageBehindUnreadableRecords(futureBatch))
                .When(_ => fixture.WhenTheHostDrains(manual))
                .Then(_ => fixture.ThenOnlyTheLocalMessageIsDelivered())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData("InputReceipt", true)]
    [InlineAutoData("InputReceipt", false)]
    [InlineAutoData("MessageId", true)]
    [InlineAutoData("MessageId", false)]
    [InlineAutoData("CorrelationId", true)]
    [InlineAutoData("CorrelationId", false)]
    [InlineAutoData("Type", true)]
    [InlineAutoData("Kind", true)]
    [InlineAutoData("Message", true)]
    [InlineAutoData("Message", false)]
    public async Task AnIncompleteEnvelopePreventsReplayDuringASweep(string field, bool omit, OwnershipFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOwnedMessageWithoutARequiredField(field, omit))
                .When(_ => fixture.WhenTheHostSweeps())
                .Then(_ => fixture.ThenTheIncompleteBatchIsPreservedWithoutSending())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AHostWithoutSagaDefinitionsCannotResendOtherApplicationsMessages(OwnershipFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAHostWithNoDefinitionsAndAPendingMessage())
                .When(_ => fixture.WhenTheHostSweeps())
                .Then(_ => fixture.ThenThePendingMessageIsUntouched())
                .BDDfy();
        }
    }

    public sealed class OwnershipFixture : IAsyncDisposable
    {
        private readonly InMemorySagaStateStore _store = new();
        private readonly Sink _delivered = new();
        private ServiceProvider _provider = null!;
        private StoredSagaState? _unreadable;
        private int _sent;

        public async Task GivenALocalMessageBehindUnreadableRecords(bool futureBatch)
        {
            _provider = Build(_store, "urn:orders", "orders", _delivered);
            var pending = JsonNode.Parse(Pending("unknown"))!;
            if (futureBatch) pending[0]!["Version"] = 42;
            var record = new SagaRecord(null, pending.ToJsonString(), futureBatch ? LocalRecord().HandledMessageIds : "{}");
            for (var i = 0; i < 100; i++)
            {
                await _store.InsertAsync("orders", i.ToString(), record);
            }

            _unreadable = await _store.FindAsync("orders", "0");
            await _store.InsertAsync("orders", "local", LocalRecord());
        }

        public async Task GivenAnOwnedMessageWithoutARequiredField(string field, bool omit)
        {
            _provider = Build(_store, "urn:orders", "orders", _delivered);
            var record = LocalRecord();
            var batch = JsonNode.Parse(record.UnsentMessages!)!.AsArray();
            if (omit)
            {
                batch[0]!.AsObject().Remove(field).ShouldBeTrue();
            }
            else
            {
                batch[0]![field] = null;
            }

            // Even a valid prefix must stay unsent if the next envelope is incomplete.
            if (field is "Kind" or "Type" or "Message")
            {
                batch.Insert(0, JsonNode.Parse(Pending("first"))![0]!.DeepClone());
            }

            await _store.InsertAsync("orders", "key", new SagaRecord(null, batch.ToJsonString(), record.HandledMessageIds));
            _unreadable = await _store.FindAsync("orders", "key");
        }

        public async Task ThenTheIncompleteBatchIsPreservedWithoutSending()
        {
            _delivered.Attempts.ShouldBeEmpty();
            (await _store.FindAsync("orders", "key")).ShouldBeEquivalentTo(_unreadable);
        }

        public async Task GivenAHostWithNoDefinitionsAndAPendingMessage()
        {
            await _store.InsertAsync("orders", "key", LocalRecord());
            _provider = Build(_store, "urn:orders", null, _delivered);
        }

        public async Task WhenTheHostSweeps() => _sent = await SweepAsync(_provider);

        public async Task WhenTheHostDrains(bool manual) => _sent = manual
            ? await _provider.GetRequiredService<SagaRecoveryOperations>().DrainAsync()
            : await SweepAsync(_provider);

        public async Task ThenOnlyTheLocalMessageIsDelivered()
        {
            _sent.ShouldBe(1);
            _delivered.Attempts.ShouldBe(new[] { "ours" });
            (await _store.FindAsync("orders", "0")).ShouldBeEquivalentTo(_unreadable);
        }

        public async Task ThenThePendingMessageIsUntouched()
        {
            _sent.ShouldBe(0);
            _delivered.Attempts.ShouldBeEmpty();
            (await _store.FindAsync("orders", "key")).ShouldNotBeNull();
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }

    private static Task<int> SweepAsync(ServiceProvider provider) =>
        provider.GetRequiredService<SagaUnsentMessageResender>().ResendAsync();

    private static SagaRecord LocalRecord() => new(null, Pending("ours"),
        new SagaHistory { InstanceId = "local" }.Remember("start", new SagaSettings(100, "urn:orders", ["orders"])));

    private static string Pending(string id) => UnsentMessages.Append(null,
        [UnsentMessages.Event(new Notice(), new MessageMetadata(id, "conversation", "start"),
            new MessageMetadata("start", "conversation", null).Identity.StorageKey)])!;

    private static ServiceProvider Build(ISagaStateStore store, string source, string? name, Sink? sink = null)
    {
        var services = new ServiceCollection();
        if (sink is not null)
        {
            services.AddSingleton<IEventHandler<Notice>>(sink);
        }

        services.AddSingleton<TimeProvider>(new LaterClock());
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Publish<Start>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseStore(_ => store);
                if (name is not null)
                {
                    sagas.Add<Workflow, State>().StartsWith<Start>(m => m.Key).Named(name);
                }
            });
            routes.Source = new Uri(source);
        });
        return services.BuildServiceProvider();
    }

    private sealed class LaterClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(1);
    }

    public sealed record Start(string Key) : IEvent;
    public sealed record Notice : IEvent;
    public sealed class State { }

    public sealed class Workflow : IStartSagaHandler<State, Start>
    {
        public Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token)
        {
            context.Finish();
            return context.PublishAsync(new Notice(), token);
        }
    }

    public sealed class Sink : IEventHandler<Notice>
    {
        public List<string> Attempts { get; } = new();
        public bool Fail { get; init; }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Attempts.Add(context.MessageId);
            return Fail ? Task.FromException(new InvalidOperationException("Unavailable")) : Task.CompletedTask;
        }
    }

    // Simulates a third-party store that implements only the original contract.
    private sealed class CustomStore : ISagaStateStore
    {
        private readonly InMemorySagaStateStore _inner = new();

        public Task<StoredSagaState?> FindAsync(string name, string key, CancellationToken token) =>
            _inner.FindAsync(name, key, token);

        public Task<string> InsertAsync(string name, string key, SagaRecord record, CancellationToken token) =>
            _inner.InsertAsync(name, key, record, token);

        public Task<string> UpdateAsync(string name, string key, SagaRecord record, string version, CancellationToken token) =>
            _inner.UpdateAsync(name, key, record, version, token);

        public Task DeleteAsync(string name, string key, string version, CancellationToken token) =>
            _inner.DeleteAsync(name, key, version, token);

        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset cutoff, int count, CancellationToken token) =>
            _inner.FindWithUnsentMessagesAsync(cutoff, count, token);
    }
}
