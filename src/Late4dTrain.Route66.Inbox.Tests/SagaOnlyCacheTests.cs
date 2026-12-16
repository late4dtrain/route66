using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Inbox.Tests;

public class SagaOnlyCacheTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CacheHitsOnlyDrainSavedMessagesAndCannotRestartATerminalSaga(bool outbox, bool useEvent)
    {
        var services = new ServiceCollection();
        var recorder = new Recorder();
        services.AddSingleton(recorder);
        services.AddSingleton<ICommandHandler<Notify>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Send<Notify>());
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("orders")
                    .StartsWith<Submit>(_ => "one").StartsWith<Submitted>(_ => "one");
            });
            if (outbox)
            {
                routes.UseOutbox(o => o.UseInMemoryStore());
            }
            else
            {
                routes.UseInbox(o => o.UseInMemoryStore());
            }
        });

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var types = new Dictionary<string, Type> { ["input"] = useEvent ? typeof(Submitted) : typeof(Submit) };
        var runner = provider.GetRequiredService<HandlerRunner>();
        var receiver = new ReceivedMessageProcessor(types, new SystemTextJsonMessageSerializer(), runner, recorder);
        var envelope = new MessageEnvelope("id", "urn:orders", "input", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, "{}"u8.ToArray());

        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.NotNull((await store.FindAsync("orders", "one"))!.UnsentMessages);
        // The updated consumer can no longer deserialize the old payload.
        // Recovery requires only the original envelope's source and ID.
        var upgraded = new NewSerializer();
        receiver = new ReceivedMessageProcessor(types, upgraded, runner, recorder);
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.Null(await store.FindAsync("orders", "one"));
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);

        Assert.Equal(1, recorder.Starts);
        Assert.Equal(2, recorder.Notifications.Count);
        Assert.Equal(recorder.Notifications[0], recorder.Notifications[1]);
        Assert.Equal(3, recorder.CacheReads);
        Assert.Equal(1, recorder.CacheWrites);
        Assert.Equal(0, upgraded.Reads);
    }

    private sealed class NewSerializer : IMessageSerializer
    {
        public int Reads { get; private set; }
        public string ContentType => "application/json";

        public Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
        {
            Reads++;
            throw new InvalidOperationException("This message version is no longer supported.");
        }
    }

    public sealed record Submit : ICommand;
    public sealed record Submitted : IEvent;
    public sealed record Notify : ICommand;
    public sealed class State { }

    public sealed class Workflow(Recorder recorder) : IStartSagaHandler<State, Submit>, IStartSagaHandler<State, Submitted>
    {
        public Task HandleAsync(ISagaContext<State, Submit> context, CancellationToken token) => Start(context, token);
        public Task HandleAsync(ISagaContext<State, Submitted> context, CancellationToken token) => Start(context, token);

        private Task Start<T>(ISagaContext<State, T> context, CancellationToken token) where T : IMessage
        {
            recorder.Starts++;
            context.Finish();
            return context.SendAsync(new Notify(), token);
        }
    }

    public sealed class Recorder : IHandledMessageStore, ICommandHandler<Notify>
    {
        public int Starts { get; set; }
        public int CacheReads { get; private set; }
        public int CacheWrites { get; private set; }
        public List<string> Notifications { get; } = new();

        public Task HandleAsync(IMessageContext<Notify> context, CancellationToken token)
        {
            Notifications.Add(context.MessageId);
            return Notifications.Count == 1 ? Task.FromException(new IOException("Offline")) : Task.CompletedTask;
        }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken)
        {
            CacheReads++;
            return Task.FromResult(CacheWrites > 0);
        }

        public Task RememberAsync(string messageId, CancellationToken cancellationToken)
        {
            CacheWrites++;
            return Task.CompletedTask;
        }
    }
}
