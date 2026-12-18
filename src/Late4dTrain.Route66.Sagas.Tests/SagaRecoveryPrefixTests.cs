using Late4dTrain.Route66.Execution;
using System.Text.Json;
using AutoFixture.Xunit2;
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
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRecoveryPrefixTests
{
    [Theory]
    [InlineAutoData(@"\uD800", false)]
    [InlineAutoData(@"\uDC00", false)]
    [InlineAutoData(null, false)]
    [InlineAutoData(@"\uD800", true)]
    [InlineAutoData(null, true)]
    public async Task AnUnpairedSurrogateCannotInterruptRecoveryOfAnEscapedReceipt(string? escape, bool inTail, RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnEscapedReceiptAndACorruptCopy(escape, inTail))
                .When(_ => fixture.WhenTheStartIsRecovered())
                .Then(_ => fixture.ThenOnlyTheValidNoticeWasRecovered())
                .And(_ => fixture.AndTheCorruptRecordIsUntouched())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ARedeliveryWithAnEvictedHistoryEntryRecoversOnlyItsOwnPendingPrefix(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailedParentAndANestedContinuation(1))
                .When(_ => fixture.WhenTheOriginalCommandArrivesAgain())
                .Then(_ => fixture.ThenOnlyThePendingParentNoticeWasRetried())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task DuplicateRecoveryCannotJumpTheQueueOrClearANestedTerminalTail(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAFailedParentAndANestedContinuation(100))
                .When(_ => fixture.WhenTheContinuationRetriesAheadOfTheParent())
                .Then(_ => fixture.ThenTheOriginalBatchIsUntouched())
                .And(_ => fixture.AndTheParentRetryPreservesTheTerminalTail())
                .And(_ => fixture.AndEachContinuationRecoversOnlyItsOwnNotice())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ANoticeWithoutACorrelationIdCannotBeCommitted(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenADirectSaga())
                .When(_ => fixture.WhenTheStartHasNoCorrelationId())
                .Then(_ => fixture.ThenTheSagaAndNoticeWereNotSaved())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task ADirectMessageIdMatchingABrokerCacheKeyIsADifferentDelivery(RecoveryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAHandledBrokerStart())
                .When(_ => fixture.WhenDirectReusesTheBrokerCacheKeyTwice())
                .Then(_ => fixture.ThenEachInputRanExactlyOnce())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheReceiptDistinguishesDirectAndBrokerInputsWithTheSameId(bool directFirst)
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
        await RecoverAsync<Start>(services, recorder.Starts[0]);
        Assert.Equal(saved.Version, (await store.FindAsync("workflow", "one"))!.Version);
        Assert.Equal(notice.MessageId, Assert.Single(recorder.Attempts));

        await RecoverAsync<Start>(services, recorder.Starts[1]);
        Assert.Equal(new[] { notice.MessageId, notice.MessageId }, recorder.Attempts);
        Assert.Null((await store.FindAsync("workflow", "one"))!.UnsentMessages);
    }

    public sealed class RecoveryFixture : IAsyncDisposable
    {
        private readonly Recorder _recorder = new();
        private readonly MessageMetadata _start = new("start", "conversation", null);
        private ServiceProvider _services = null!;
        private ISagaStateStore Store => _services.GetRequiredService<ISagaStateStore>();
        private MessageMetadata _first = null!;
        private StoredSagaState _original = null!;
        private UnsentMessage[] _batch = null!;
        private UnsentMessage[] _tail = null!;
        private StoredSagaState _corrupt = null!;
        private Exception? _failure;

        public void GivenADirectSaga() => _services = Build(_recorder);

        public async Task WhenTheStartHasNoCorrelationId()
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("start", " ", null));
            _failure = await Record.ExceptionAsync(() => _services.GetRequiredService<ICommandRouter>().SendAsync(new Start(Emit: true)));
        }

        public async Task ThenTheSagaAndNoticeWereNotSaved()
        {
            // Direct rejects invalid restored identities before routing, ahead of saga JSON capture.
            _failure.ShouldBeOfType<InvalidOperationException>();
            _recorder.Starts.ShouldBeEmpty();
            (await Store.FindAsync("workflow", "one")).ShouldBeNull();
            _recorder.Attempts.ShouldBeEmpty();
        }

        public async Task GivenAHandledBrokerStart()
        {
            _services = Build(_recorder);
            var receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["start"] = typeof(Start) },
                new SystemTextJsonMessageSerializer(), _services.GetRequiredService<HandlerRunner>());
            var envelope = new MessageEnvelope("broker-id", "urn:producer", "start", DateTimeOffset.UtcNow,
                "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Start(Emit: false)));
            (await receiver.ProcessAsync(envelope)).IsHandled.ShouldBeTrue();
        }

        public async Task WhenDirectReusesTheBrokerCacheKeyTwice()
        {
            var broker = _recorder.Starts.ShouldHaveSingleItem();
            var direct = new MessageMetadata(broker.Identity.HandledKey, broker.CorrelationId, null);
            var router = _services.GetRequiredService<ICommandRouter>();
            for (var i = 0; i < 2; i++)
            {
                using var identity = MessageScope.BeginSendingAs(direct);
                await router.SendAsync(new Start(Emit: false));
            }
        }

        public void ThenEachInputRanExactlyOnce() =>
            _recorder.Starts.Select(start => start.IsBrokerDelivery).ShouldBe(new[] { true, false });

        public async Task GivenAnEscapedReceiptAndACorruptCopy(string? escape, bool inTail)
        {
            _services = Build(_recorder);
            using (MessageScope.BeginSendingAs(_start))
            {
                await _services.GetRequiredService<ICommandRouter>().SendAsync(new Start(Emit: true));
            }

            _original = (await Store.FindAsync("workflow", "one"))!;
            var receipt = _start.Identity.StorageKey;
            var batch = _original.UnsentMessages!;
            // The text filter inspects only the first receipt. A corrupt tail reaches the
            // runtime through the ordinary fast path for a matching first envelope.
            var malformed = batch.Replace(receipt, (escape ?? "\uD800") + receipt[1..], StringComparison.Ordinal);
            var copy = inTail ? batch[..^1] + "," + malformed[1..] : " " + malformed;
            await Store.InsertAsync("workflow", "corrupt", new SagaRecord(_original.State, copy, _original.HandledMessageIds));
            _corrupt = (await Store.FindAsync("workflow", "corrupt"))!;
            var valid = batch.Replace(receipt, $@"\u{(int)receipt[0]:X4}" + receipt[1..], StringComparison.Ordinal);
            await Store.UpdateAsync("workflow", "one", new SagaRecord(_original.State, valid, _original.HandledMessageIds), _original.Version);
        }

        public Task WhenTheStartIsRecovered() => RecoverAsync<Start>(_services, _start);

        public async Task ThenOnlyTheValidNoticeWasRecovered()
        {
            var notice = Read(_original).ShouldHaveSingleItem();
            _recorder.Attempts.ShouldBe(new[] { notice.MessageId, notice.MessageId });
            _recorder.Starts.Count.ShouldBe(1);
            (await Store.FindAsync("workflow", "one"))!.UnsentMessages.ShouldBeNull();
        }

        public async Task AndTheCorruptRecordIsUntouched() =>
            (await Store.FindAsync("workflow", "corrupt")).ShouldBeEquivalentTo(_corrupt);

        public async Task GivenAFailedParentAndANestedContinuation(int historySize)
        {
            _services = Build(_recorder, historySize);
            await SendOriginalAsync();

            // The Direct continuation was checkpointed before the parent's notice failed.
            _first = _recorder.Continuations.ShouldHaveSingleItem();
            _original = (await Store.FindAsync("workflow", "one"))!;
            _batch = Read(_original);
            _batch.Length.ShouldBe(2);
            _batch[0].MessageId.ShouldNotBe(_first.MessageId);
            _recorder.Attempts.ShouldBe(new[] { _batch[0].MessageId });
        }

        private async Task SendOriginalAsync()
        {
            using var identity = MessageScope.BeginSendingAs(_start);
            await _services.GetRequiredService<ICommandRouter>().SendAsync(new Start(Emit: true, Reenter: true));
        }

        public Task WhenTheOriginalCommandArrivesAgain()
        {
            SagaHistory.Read(_original).MessageIds.ShouldNotContain(_start.Identity.StorageKey);
            return SendOriginalAsync();
        }

        public async Task ThenOnlyThePendingParentNoticeWasRetried()
        {
            _recorder.Starts.ShouldHaveSingleItem();
            _recorder.Continuations.ShouldHaveSingleItem();
            _recorder.Attempts.ShouldBe(new[] { _batch[0].MessageId, _batch[0].MessageId });
            Read((await Store.FindAsync("workflow", "one"))!).ShouldHaveSingleItem().MessageId.ShouldBe(_batch[1].MessageId);
        }

        public Task WhenTheContinuationRetriesAheadOfTheParent() => RecoverAsync<Continue>(_services, _first);

        public async Task ThenTheOriginalBatchIsUntouched()
        {
            (await Store.FindAsync("workflow", "one"))!.Version.ShouldBe(_original.Version);
            _recorder.Attempts.ShouldHaveSingleItem();
        }

        public async Task AndTheParentRetryPreservesTheTerminalTail()
        {
            // Retrying the parent's remaining notice re-enters the
            // saga and finishes it, appending a new notice behind the existing tail.
            _recorder.FinishOnRetry = true;
            await RecoverAsync<Start>(_services, _start);
            var terminal = (await Store.FindAsync("workflow", "one"))!;
            terminal.State.ShouldBeNull();
            _tail = Read(terminal);
            _recorder.Continuations.Count.ShouldBe(2);
            _tail.Length.ShouldBe(2);
            _tail[0].MessageId.ShouldBe(_batch[1].MessageId);
            _tail[1].CausationId.ShouldBe(_recorder.Continuations[1].MessageId);
            _recorder.Attempts.ShouldBe(new[] { _batch[0].MessageId, _batch[0].MessageId });
        }

        public async Task AndEachContinuationRecoversOnlyItsOwnNotice()
        {
            await RecoverAsync<Continue>(_services, _first);
            var remaining = (await Store.FindAsync("workflow", "one"))!;
            remaining.State.ShouldBeNull();
            Read(remaining).ShouldHaveSingleItem().MessageId.ShouldBe(_tail[1].MessageId);
            await RecoverAsync<Continue>(_services, _recorder.Continuations[1]);

            (await Store.FindAsync("workflow", "one")).ShouldBeNull();
            _recorder.Attempts.ShouldBe(new[] { _batch[0].MessageId, _batch[0].MessageId, _tail[0].MessageId, _tail[1].MessageId });
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }

    private static UnsentMessage[] Read(StoredSagaState stored) =>
        JsonSerializer.Deserialize<UnsentMessage[]>(stored.UnsentMessages!)!;

    private static Task RecoverAsync<T>(IServiceProvider services, MessageMetadata input) where T : IMessage
    {
        var recovery = new SagaMessageRecovery<Workflow, State, T>(
            services.GetRequiredService<SagaDefinition<Workflow, State>>(),
            services.GetRequiredService<ISagaStateStore>(), services.GetRequiredService<IRoute66Router>(),
            services.GetRequiredService<SagaSettings>());
        var operation = typeof(ICommand).IsAssignableFrom(typeof(T)) ? HandlerOperation.Command : HandlerOperation.Event;
        return recovery.RecoverAsync(new DeliveryInfo(typeof(T), operation, input), CancellationToken.None);
    }

    private static ServiceProvider Build(Recorder recorder, int historySize = 100)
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
                sagas.HandledMessageIdsToKeep = historySize;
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
            recorder.Starts.Add(DeliveryInfo.Current!.Metadata);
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
        public List<MessageMetadata> Starts { get; } = new();
        public List<MessageMetadata> Continuations { get; } = new();
        public List<string> Attempts { get; } = new();
        public bool FinishOnRetry { get; set; }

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
