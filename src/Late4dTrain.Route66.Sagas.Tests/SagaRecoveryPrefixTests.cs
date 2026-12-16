using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRecoveryPrefixTests
{
    [Fact]
    public async Task DuplicateRecoveryCannotJumpTheQueueOrClearANestedTerminalTail()
    {
        var recorder = new Recorder { FinishOnRetry = true };
        await using var services = Build(recorder);
        var store = services.GetRequiredService<ISagaStateStore>();
        var start = new MessageMetadata("start", "conversation", null);
        using (MessageScope.BeginSendingAs(start))
        {
            await services.GetRequiredService<ICommandRouter>().SendAsync(new Start(Emit: true, Reenter: true));
        }

        // The first Direct continuation appended its notice before the parent's notice failed.
        var first = Assert.Single(recorder.Continuations);
        var original = (await store.FindAsync("workflow", "one"))!;
        var batch = Read(original);
        Assert.Equal(3, batch.Length);
        Assert.Equal(first.MessageId, batch[0].MessageId);
        Assert.Equal(new[] { batch[1].MessageId }, recorder.Attempts);

        await RecoverAsync<Continue>(services, first);
        Assert.Equal(original.Version, (await store.FindAsync("workflow", "one"))!.Version);
        Assert.Single(recorder.Attempts);

        // Retrying the parent sends its two items. The second item re-enters the
        // saga and finishes it, appending a new notice behind the existing tail.
        await RecoverAsync<Start>(services, start);
        var terminal = (await store.FindAsync("workflow", "one"))!;
        Assert.Null(terminal.State);
        var tail = Read(terminal);
        Assert.Equal(2, recorder.Continuations.Count);
        Assert.Equal(2, tail.Length);
        Assert.Equal(batch[2].MessageId, tail[0].MessageId);
        Assert.Equal(recorder.Continuations[1].MessageId, tail[1].CausationId);
        Assert.Equal(new[] { batch[1].MessageId, batch[1].MessageId }, recorder.Attempts);

        await RecoverAsync<Continue>(services, first);
        var remaining = (await store.FindAsync("workflow", "one"))!;
        Assert.Null(remaining.State);
        Assert.Equal(tail[1].MessageId, Assert.Single(Read(remaining)).MessageId);
        await RecoverAsync<Continue>(services, recorder.Continuations[1]);

        Assert.Null(await store.FindAsync("workflow", "one"));
        Assert.Equal(new[] { batch[1].MessageId, batch[1].MessageId, tail[0].MessageId, tail[1].MessageId },
            recorder.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyCausationSharedByDirectAndBrokerInputsIsLeftToTheResender(bool directFirst)
    {
        var recorder = new Recorder();
        await using var services = Build(recorder);
        var store = services.GetRequiredService<ISagaStateStore>();
        var router = services.GetRequiredService<IRoute66Router>();
        var direct = new MessageMetadata("shared", "conversation", null);
        var receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["start"] = typeof(Start) },
            new SystemTextJsonMessageSerializer(), services.GetRequiredService<HandlerRunner>());

        async Task DeliverAsync(bool viaDirect, bool emit)
        {
            var command = new Start(emit);
            if (viaDirect)
            {
                using var identity = MessageScope.BeginSendingAs(direct);
                await router.SendAsync(command);
                return;
            }

            var envelope = new MessageEnvelope(direct.MessageId, "urn:producer", "start", DateTimeOffset.UtcNow,
                "application/json", direct.CorrelationId, null, JsonSerializer.SerializeToUtf8Bytes(command));
            Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        }

        await DeliverAsync(directFirst, emit: false);
        await DeliverAsync(!directFirst, emit: true);
        var saved = (await store.FindAsync("workflow", "one"))!;
        Assert.Equal(2, SagaHistory.Read(saved).MessageIds.Count);
        var notice = Assert.Single(Read(saved));
        Assert.Equal(direct.MessageId, notice.CausationId);
        notice.InputReceipt = null;
        var legacy = new SagaRecord(saved.State, UnsentMessages.Append(null, [notice]), saved.HandledMessageIds);
        var version = await store.UpdateAsync("workflow", "one", legacy, saved.Version);

        await RecoverAsync<Start>(services, direct);
        Assert.Equal(version, (await store.FindAsync("workflow", "one"))!.Version);
        Assert.Equal(notice.MessageId, Assert.Single(recorder.Attempts));

        var resender = new SagaUnsentMessageResender(store, router, TimeProvider.System, NullLogger.Instance,
            TimeSpan.FromMinutes(-1), services.GetRequiredService<SagaSettings>());
        await resender.ResendAsync();
        Assert.Equal(new[] { notice.MessageId, notice.MessageId }, recorder.Attempts);
        Assert.Null((await store.FindAsync("workflow", "one"))!.UnsentMessages);
    }

    private static UnsentMessage[] Read(StoredSagaState stored) =>
        JsonSerializer.Deserialize<UnsentMessage[]>(stored.UnsentMessages!)!;

    private static Task RecoverAsync<T>(IServiceProvider services, MessageMetadata input) where T : IMessage
    {
        var recovery = new SagaMessageRecovery<Workflow, State, T>(
            services.GetRequiredService<SagaDefinition<Workflow, State>>(),
            services.GetRequiredService<ISagaStateStore>(), services.GetRequiredService<IRoute66Router>(),
            services.GetRequiredService<SagaSettings>());
        return recovery.RetryPendingAsync(input, CancellationToken.None);
    }

    private static ServiceProvider Build(Recorder recorder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<IEventHandler<Notice>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Start>();
                direct.Send<Continue>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("workflow")
                    .StartsWith<Start>(_ => "one")
                    .ContinuesWith<Continue>(_ => "one");
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public sealed record Start(bool Emit, bool Reenter = false) : ICommand;
    public sealed record Continue(bool Finish) : ICommand;
    public sealed record Notice(bool Parent) : IEvent;
    public sealed class State { }

    public sealed class Workflow(Recorder recorder) : IStartSagaHandler<State, Start>, IContinueSagaHandler<State, Continue>
    {
        public async Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token)
        {
            if (context.Message.Reenter)
            {
                await context.SendAsync(new Continue(false), token);
            }

            if (context.Message.Emit)
            {
                await context.PublishAsync(new Notice(true), token);
            }
        }

        public Task HandleAsync(ISagaContext<State, Continue> context, CancellationToken token)
        {
            recorder.Continuations.Add(new MessageMetadata(context.MessageId, context.CorrelationId, context.CausationId));
            if (context.Message.Finish)
            {
                context.Finish();
            }

            return context.PublishAsync(new Notice(false), token);
        }
    }

    public sealed class Recorder : IEventHandler<Notice>
    {
        public List<MessageMetadata> Continuations { get; } = new();
        public List<string> Attempts { get; } = new();
        public bool FinishOnRetry { get; init; }

        public async Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Attempts.Add(context.MessageId);
            if (Attempts.Count == 1)
            {
                throw new IOException("Parent notice failed.");
            }

            if (FinishOnRetry && context.Message.Parent)
            {
                await context.SendAsync(new Continue(true), token);
            }
        }
    }
}
