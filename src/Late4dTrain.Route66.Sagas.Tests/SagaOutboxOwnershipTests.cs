using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaOutboxOwnershipTests
{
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
        pending!.State.Should().BeNull();
        pending.UnsentMessages.Should().Contain(failed.Attempts.Single());

        (await SweepAsync(other)).Should().Be(0);
        (await store.FindAsync("orders", "1")).Should().BeEquivalentTo(pending);

        if (otherName == "orders")
        {
            // An incoming message cannot flush another application's batch either.
            var publish = () => other.GetRequiredService<IEventRouter>().PublishAsync(new Start("1"));
            await publish.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different Route66 source*");
            (await store.FindAsync("orders", "1")).Should().BeEquivalentTo(pending);
        }

        (await SweepAsync(replica)).Should().Be(1);
        delivered.Attempts.Should().Equal(failed.Attempts);
        (await store.FindAsync("orders", "1")).Should().BeNull();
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

        // Old stores have no recorded source. Registration by saga name still scopes their recovery.
        await store.InsertAsync("orders", "local", new SagaRecord(null, Pending("ours"), """["start"]"""));
        (await SweepAsync(provider)).Should().Be(1);
        delivered.Attempts.Should().Equal("ours");
        (await store.FindAsync("orders", "local")).Should().BeNull();
        (await store.FindWithUnsentMessagesAsync(DateTimeOffset.MaxValue, 200)).Should().HaveCount(105);
    }

    [Fact]
    public async Task UnreadableOwnershipCannotStarveLaterMessagesOrBeOverwritten()
    {
        var store = new InMemorySagaStateStore();
        var delivered = new Sink();
        await using var provider = Build(store, "urn:orders", "orders", delivered);
        for (var i = 0; i < 100; i++)
        {
            await store.InsertAsync("orders", i.ToString(), new SagaRecord(null, Pending("unknown"), "{}"));
        }

        var unreadable = await store.FindAsync("orders", "0");
        await store.InsertAsync("orders", "local", new SagaRecord(null, Pending("ours"), null));
        (await SweepAsync(provider)).Should().Be(1);
        delivered.Attempts.Should().Equal("ours");
        (await store.FindAsync("orders", "0")).Should().BeEquivalentTo(unreadable);
    }

    [Fact]
    public async Task AHostWithoutSagaDefinitionsCannotResendOtherApplicationsMessages()
    {
        var store = new InMemorySagaStateStore();
        await store.InsertAsync("orders", "key", new SagaRecord(null, Pending("unowned"), null));
        await using var provider = Build(store, "urn:empty", null);
        (await SweepAsync(provider)).Should().Be(0);
        (await store.FindAsync("orders", "key")).Should().NotBeNull();
    }

    private static Task<int> SweepAsync(ServiceProvider provider) =>
        provider.GetRequiredService<SagaUnsentMessageResender>().ResendAsync();

    private static string Pending(string id) => UnsentMessages.Append(null,
        [UnsentMessages.Event(new Notice(), new MessageMetadata(id, "conversation", "start"))])!;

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
