using System.Text.Json.Nodes;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public class SagaReceiptRecoveryTests
{
    private readonly Recorder _recorder = new();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecoveryAfterRestartChecksTheSavedDeliveryAndOwnerEvenOnOlderStores(bool custom, bool legacy)
    {
        ISagaStateStore store = custom ? new CustomStore() : new InMemorySagaStateStore();
        var receipts = new InMemoryInboxStore();
        _recorder.FailSends = true;
        await using (var first = Build(false, decorateFirst: true, store: store, receipts: receipts))
        {
            await PublishAsync(first, "open", new Opened(" order "));
        }

        var original = Assert.Single(_recorder.Deliveries);
        var saved = (await store.FindAsync("A", "order"))!;
        var batch = JsonNode.Parse(saved.UnsentMessages!)!.AsArray();
        var message = batch[0]!.AsObject();
        var receipt = message["InputReceipt"]!.GetValue<string>();

        // Neither a matching receipt on a foreign record nor a matching string
        // inside an unrelated business payload permits dispatch.
        var foreign = JsonNode.Parse(saved.HandledMessageIds!)!;
        foreign["Owner"] = "urn:another-app";
        await store.InsertAsync("A", "foreign", new SagaRecord(null, saved.UnsentMessages, foreign.ToJsonString()));
        var other = batch.DeepClone();
        other[0]!["InputReceipt"] = "another";
        other[0]!["Message"]!["InputReceipt"] = receipt;
        await store.InsertAsync("A", "other", new SagaRecord(null, other.ToJsonString(), saved.HandledMessageIds));
        await store.InsertAsync("A", "damaged", new SagaRecord(null, "[null]", saved.HandledMessageIds));
        if (legacy)
        {
            message.Remove("InputReceipt");
            await store.UpdateAsync("A", "order", new SagaRecord(saved.State, batch.ToJsonString(), saved.HandledMessageIds),
                saved.Version);
        }

        _recorder.FailSends = false;
        await using var restarted = Build(false, decorateFirst: true, store: store, receipts: receipts);
        await PublishAsync(restarted, "open", new Opened(" order "));

        Assert.Equal(new[] { original, original }, _recorder.Deliveries);
        Assert.Equal(new[] { "opened", "decorator", "start A" }, _recorder.Steps);
        Assert.Null((await store.FindAsync("A", "order"))!.UnsentMessages);
        Assert.NotNull((await store.FindAsync("A", "foreign"))!.UnsentMessages);
        Assert.NotNull((await store.FindAsync("A", "other"))!.UnsentMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommittedCancellationCannotCancelAReplacementAtTheSameKey(bool useOutbox)
    {
        await using var provider = Build(useOutbox);
        var store = provider.GetRequiredService<ISagaStateStore>();
        await PublishAsync(provider, "first", new Opened("order"));
        await PublishAsync(provider, "cancel", new Cancelled("order"));
        Assert.Null(await store.FindAsync("A", "order"));
        await PublishAsync(provider, "replacement", new Opened("order"));
        var replacement = await store.FindAsync("A", "order");
        Assert.NotNull(replacement);

        await PublishAsync(provider, "cancel", new Cancelled("order"));

        var current = await store.FindAsync("A", "order");
        Assert.NotNull(current);
        Assert.Equal(replacement.Version, current.Version);
        Assert.Equal(new[] { "opened", "start A", "cancelled", "cancel A", "opened", "start A" }, _recorder.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingSendsRecoverInRegistrationOrderWhenOnlyTheFirstSagaIsDecorated(bool useOutbox)
    {
        await using var provider = Build(useOutbox, decorateFirst: true, addSecond: true);
        var store = provider.GetRequiredService<ISagaStateStore>();
        _recorder.FailSends = true;
        await PublishAsync(provider, "open", new Opened("order"));
        var original = _recorder.Deliveries.ToArray();
        Assert.Equal(new[] { "A", "B" }, original.Select(send => send.Saga));
        Assert.NotNull((await store.FindAsync("A", "order"))!.UnsentMessages);
        Assert.NotNull((await store.FindAsync("B", "order"))!.UnsentMessages);

        _recorder.FailSends = false;
        await PublishAsync(provider, "open", new Opened("order"));

        Assert.Equal(original.Concat(original), _recorder.Deliveries);
        Assert.Equal(new[] { "opened", "decorator", "start A", "start B" }, _recorder.Steps);
        Assert.Null((await store.FindAsync("A", "order"))!.UnsentMessages);
        Assert.Null((await store.FindAsync("B", "order"))!.UnsentMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedeliveryDoesNotEvaluateTheSagaKeyWhenTheDecoratorIgnoredTheMessage(bool useOutbox)
    {
        await using var provider = Build(useOutbox, decorateFirst: true);
        await PublishAsync(provider, "invalid", new Opened(null));

        await PublishAsync(provider, "invalid", new Opened(null));

        Assert.Equal(new[] { "opened", "decorator" }, _recorder.Steps);
        Assert.Empty(_recorder.Deliveries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryUsesTheKeyThatReachedTheSagaAfterNormalization(bool useOutbox)
    {
        await using var provider = Build(useOutbox, decorateFirst: true);
        var store = provider.GetRequiredService<ISagaStateStore>();
        _recorder.FailSends = true;
        await PublishAsync(provider, "open", new Opened(" order "));
        var original = Assert.Single(_recorder.Deliveries);
        Assert.NotNull((await store.FindAsync("A", "order"))!.UnsentMessages);
        Assert.Null(await store.FindAsync("A", " order "));

        _recorder.FailSends = false;
        await PublishAsync(provider, "open", new Opened(" order "));

        Assert.Equal(new[] { original, original }, _recorder.Deliveries);
        Assert.Equal(new[] { "opened", "decorator", "start A" }, _recorder.Steps);
        Assert.Null((await store.FindAsync("A", "order"))!.UnsentMessages);
    }

    private static async Task PublishAsync<TEvent>(IServiceProvider provider, string id, TEvent message) where TEvent : IEvent
    {
        using var identity = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
        await provider.GetRequiredService<IEventRouter>().PublishAsync(message);
    }

    private ServiceProvider Build(bool useOutbox, bool decorateFirst = false, bool addSecond = false,
        ISagaStateStore? store = null, IInboxStore? receipts = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_recorder);
        services.AddSingleton<IEventHandler<Opened>>(_recorder);
        services.AddSingleton<IEventHandler<Cancelled>>(_recorder);
        services.AddSingleton<ICommandHandler<Notify>>(_recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Publish<Opened>();
                direct.Publish<Cancelled>();
                direct.Send<Notify>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseStore(_ => store ?? new InMemorySagaStateStore());
                sagas.Add<FirstSaga, State>().Named("A")
                    .StartsWith<Opened>(message => message.Key ?? throw new InvalidOperationException("Missing order key."))
                    .CancelsWith<Cancelled>(message => message.Key);
                if (addSecond)
                {
                    sagas.Add<SecondSaga, State>().Named("B").StartsWith<Opened>(message => message.Key!);
                }
            });
            if (useOutbox)
            {
                routes.UseOutbox(options =>
                {
                    options.For<Opened>();
                    options.For<Cancelled>();
                    options.UseInMemoryStore();
                });
            }
            else
            {
                routes.UseInbox(options =>
                {
                    options.For<Opened>();
                    options.For<Cancelled>();
                    options.UseStore(receipts ?? new InMemoryInboxStore());
                });
            }
        });

        if (decorateFirst)
        {
            // Replace A in place so that B still follows it in the subscriber list.
            var first = services.First(d => d.ServiceType == typeof(IEventHandler<Opened>) && d.ImplementationType is not null);
            services[services.IndexOf(first)] = ServiceDescriptor.Transient<IEventHandler<Opened>>(provider =>
                new ValidateAndNormalize(_recorder, (IEventHandler<Opened>)ActivatorUtilities.CreateInstance(provider, first.ImplementationType!)));
        }

        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Opened(string? Key) : IEvent;
    public sealed record Cancelled(string Key) : IEvent;
    public sealed record Notify(string Saga) : ICommand;
    public sealed class State { }

    // Third-party stores need only the original public contract.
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
        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset before, int count, CancellationToken token) =>
            _inner.FindWithUnsentMessagesAsync(before, count, token);
    }

    private sealed class ValidateAndNormalize(Recorder recorder, IEventHandler<Opened> inner) : IEventHandler<Opened>
    {
        public Task HandleAsync(IMessageContext<Opened> context, CancellationToken token)
        {
            recorder.Steps.Add("decorator");
            if (context.Message.Key is null)
            {
                return Task.CompletedTask;
            }

            var normalized = new Opened(context.Message.Key.Trim());
            var metadata = new MessageMetadata(context.MessageId, context.CorrelationId, context.CausationId);
            return inner.HandleAsync(new MessageContext<Opened>(normalized, metadata, context), token);
        }
    }

    public sealed class FirstSaga(Recorder recorder) : IStartSagaHandler<State, Opened>, ICancelSagaHandler<State, Cancelled>
    {
        public Task HandleAsync(ISagaContext<State, Opened> context, CancellationToken token)
        {
            recorder.Steps.Add("start A");
            return context.SendAsync(new Notify("A"), token);
        }

        public Task HandleAsync(ISagaContext<State, Cancelled> context, CancellationToken token)
        {
            recorder.Steps.Add("cancel A");
            return Task.CompletedTask;
        }
    }

    public sealed class SecondSaga(Recorder recorder) : IStartSagaHandler<State, Opened>
    {
        public Task HandleAsync(ISagaContext<State, Opened> context, CancellationToken token)
        {
            recorder.Steps.Add("start B");
            return context.SendAsync(new Notify("B"), token);
        }
    }

    public sealed class Recorder : IEventHandler<Opened>, IEventHandler<Cancelled>, ICommandHandler<Notify>
    {
        public List<string> Steps { get; } = new();
        public List<(string Saga, string Id)> Deliveries { get; } = new();
        public bool FailSends { get; set; }

        public Task HandleAsync(IMessageContext<Opened> context, CancellationToken token)
        {
            Steps.Add("opened");
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Cancelled> context, CancellationToken token)
        {
            Steps.Add("cancelled");
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Notify> context, CancellationToken token)
        {
            Deliveries.Add((context.Message.Saga, context.MessageId));
            if (FailSends)
            {
                throw new IOException("Notification failed.");
            }

            return Task.CompletedTask;
        }
    }
}
