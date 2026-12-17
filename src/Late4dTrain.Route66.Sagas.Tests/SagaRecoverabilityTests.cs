using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaRecoverabilityTests
{
    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task RetryingAFailedCancellationCannotCancelTheReplacementUnderTheSameKey(bool worker, RetryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOpenWorkflow(worker))
                .When(_ => fixture.WhenItsCancellationFailsAfterReplacement())
                .Then(_ => fixture.ThenTheRetryLeavesTheReplacementUntouched())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task AForwardedContextSharesATerminalStepOnlyWithinOneDispatch(bool cancel, RetryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAWorkerDecorator())
                .When(_ => fixture.WhenATerminalStepRetries(cancel))
                .Then(_ => fixture.ThenTheStepAndItsNoticeRanOnce(cancel))
                .And(_ => fixture.AndANewDispatchCanReuseTheSameIdentity(cancel))
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task AForwardedContextPreservesTheBrokerReceiptForRecovery(RetryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOpenWorkflow(true))
                .When(_ => fixture.WhenABrokerUpdateLeavesAPendingNotice())
                .Then(_ => fixture.ThenTheNoticeBelongsToTheOriginalProducer())
                .And(_ => fixture.AndTheNoticeCanBeRecoveredWithoutRepeatingTheUpdate())
                .BDDfy();
        }
    }

    [Theory]
    [AutoData]
    public async Task RetryingTheSameInstanceReloadsStateAndDiscardsMessagesFromTheFailedAttempt(RetryFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenAnOpenWorkflow(false))
                .When(_ => fixture.WhenAnUpdateFailsAndRetries())
                .Then(_ => fixture.ThenOnlyTheRetriedUpdateAndItsNoticeAreSaved())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLaterSubscriberCannotRepeatATerminalStartAfterItsRecordIsDeleted(bool cancel)
    {
        var probe = new Probe();
        await using var provider = Build(probe);
        var router = provider.GetRequiredService<IEventRouter>();
        var store = provider.GetRequiredService<ISagaStateStore>();

        await router.PublishAsync(new CompleteImmediately(cancel));

        var startId = probe.Starts.ShouldHaveSingleItem();
        probe.SubscriberAttempts.ShouldBe(new[] { startId, startId });
        probe.SubscriberSawDeletedRecord.ShouldBe(new[] { true, true });
        probe.Delivered.ShouldBe(new[] { cancel ? "cancelled" : "finished" });
        (await store.FindAsync("workflow", "key")).ShouldBeNull();

        // A separate publication can still start another workflow under the same key.
        await router.PublishAsync(new CompleteImmediately(cancel));
        probe.Starts.Count.ShouldBe(2);
        probe.Starts.ShouldBeUnique();
        probe.Delivered.Count.ShouldBe(2);
    }

    public sealed class RetryFixture : IAsyncDisposable
    {
        private readonly Probe _probe = new();
        private ServiceProvider _provider = null!;
        private IEventRouter Router => _provider.GetRequiredService<IEventRouter>();
        private ISagaStateStore Store => _provider.GetRequiredService<ISagaStateStore>();
        private StoredSagaState? _replacement;

        private readonly MessageMetadata _input = new("shared", "conversation", null);

        public void GivenAWorkerDecorator() => _provider = Build(_probe, worker: true);

        public Task WhenATerminalStepRetries(bool cancel) =>
            _provider.GetRequiredService<HandlerRunner>().RunEventHandlersAsync(new CompleteImmediately(cancel), _input);

        public void ThenTheStepAndItsNoticeRanOnce(bool cancel)
        {
            _probe.SubscriberAttempts.ShouldBe(new[] { _input.MessageId, _input.MessageId });
            _probe.SubscriberSawDeletedRecord.ShouldBe(new[] { true, true });
            _probe.Starts.ShouldBe(new[] { _input.MessageId });
            _probe.Delivered.ShouldBe(new[] { cancel ? "cancelled" : "finished" });
            DeliveryInfo.Current.ShouldBeNull();
        }

        public async Task AndANewDispatchCanReuseTheSameIdentity(bool cancel)
        {
            await WhenATerminalStepRetries(cancel);
            _probe.Starts.ShouldBe(new[] { _input.MessageId, _input.MessageId });
            _probe.Delivered.Count.ShouldBe(2);
            _probe.Forwarded.Count.ShouldBe(3);
            _probe.Forwarded.ShouldAllBe(context => DeliveryInfo.ForContext(context) == null);
            DeliveryInfo.Current.ShouldBeNull();
        }

        public async Task GivenAnOpenWorkflow(bool worker)
        {
            _provider = Build(_probe, worker);
            await Router.PublishAsync(new Open(1));
        }

        public async Task WhenABrokerUpdateLeavesAPendingNotice()
        {
            var receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["update"] = typeof(Update) },
                new SystemTextJsonMessageSerializer(), _provider.GetRequiredService<HandlerRunner>());
            var envelope = new MessageEnvelope(_input.MessageId, "urn:producer", "update", DateTimeOffset.UtcNow,
                "application/json", _input.CorrelationId, null, JsonSerializer.SerializeToUtf8Bytes(new Update()));
            _probe.FailNotice = true;
            (await receiver.ProcessAsync(envelope)).IsHandled.ShouldBeTrue();
        }

        public async Task ThenTheNoticeBelongsToTheOriginalProducer()
        {
            var original = _probe.Original!.Metadata;
            original.IsBrokerDelivery.ShouldBeTrue();
            var saved = (await Store.FindAsync("workflow", "key"))!;
            SagaHistory.Read(saved).MessageIds.ShouldContain(original.Identity.StorageKey);
            var notice = JsonSerializer.Deserialize<UnsentMessage[]>(saved.UnsentMessages!)!.ShouldHaveSingleItem();
            notice.InputReceipt.ShouldBe(original.Identity.StorageKey);
            notice.CorrelationId.ShouldBe(_input.CorrelationId);
            notice.CausationId.ShouldBe(_input.MessageId);
        }

        public async Task AndTheNoticeCanBeRecoveredWithoutRepeatingTheUpdate()
        {
            _probe.FailNotice = false;
            await using var scope = _provider.CreateAsyncScope();
            var recovery = scope.ServiceProvider.GetRequiredService<IDuplicateRecovery<Update>>();
            await recovery.RecoverAsync(_probe.Original!, CancellationToken.None);
            _probe.ValuesAtEntry.Count.ShouldBe(2);
            _probe.Delivered.ShouldBe(new[] { "updated 2" });
            (await Store.FindAsync("workflow", "key"))!.UnsentMessages.ShouldBeNull();
        }

        public async Task WhenItsCancellationFailsAfterReplacement()
        {
            var cancellation = Router.PublishAsync(new Abandon());
            await _probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Router.PublishAsync(new Close());
            await Router.PublishAsync(new Open(2));
            _replacement = await Store.FindAsync("workflow", "key");
            JsonSerializer.Deserialize<State>(_replacement!.State!)!.Generation.ShouldBe(2);

            _probe.Release.SetResult();
            await cancellation;
        }

        public async Task ThenTheRetryLeavesTheReplacementUntouched()
        {
            _probe.CancellationAttempts.ShouldBe(new[] { 1 });
            (await Store.FindAsync("workflow", "key")).ShouldBeEquivalentTo(_replacement);
        }

        public Task WhenAnUpdateFailsAndRetries() => Router.PublishAsync(new Update());

        public async Task ThenOnlyTheRetriedUpdateAndItsNoticeAreSaved()
        {
            _probe.ValuesAtEntry.ShouldBe(new[] { 0, 0 });
            _probe.Delivered.ShouldBe(new[] { "updated 2" });
            var saved = await Store.FindAsync("workflow", "key");
            JsonSerializer.Deserialize<State>(saved!.State!)!.Value.ShouldBe(2);
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }

    private static ServiceProvider Build(Probe probe, bool worker = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddSingleton<IEventHandler<Notice>>(probe);
        services.AddRoute66(routes =>
        {
            routes.UseRecoverability(options =>
            {
                options.MaxRetries = 1;
                options.InitialDelay = TimeSpan.Zero;
                options.ShouldRetry = exception => exception is IOException;
            });
            routes.UseDirect(direct =>
            {
                direct.Publish<Open>();
                direct.Publish<Close>();
                direct.Publish<Abandon>();
                direct.Publish<Update>();
                direct.Publish<CompleteImmediately>();
                direct.Publish<Notice>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Workflow, State>().Named("workflow")
                    .StartsWith<Open>(_ => "key")
                    .EndsWith<Close>(_ => "key")
                    .CancelsWith<Abandon>(_ => "key")
                    .ContinuesWith<Update>(_ => "key")
                    .StartsWith<CompleteImmediately>(_ => "key");
            });
        });
        if (worker)
        {
            Decorate<CompleteImmediately>();
            Decorate<Abandon>();
            Decorate<Update>();
        }
        // This subscriber runs after the saga adapter, once its terminal record is gone.
        services.AddTransient<IEventHandler<CompleteImmediately>, LaterSubscriber>();
        return services.BuildServiceProvider(validateScopes: true);

        void Decorate<T>() where T : IEvent
        {
            var adapter = services.Single(d => d.ServiceType == typeof(IEventHandler<T>));
            services.Remove(adapter);
            services.AddTransient<IEventHandler<T>>(provider => new Worker<T>(probe,
                (IEventHandler<T>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
        }
    }

    private sealed class Worker<T>(Probe probe, IEventHandler<T> inner) : IEventHandler<T> where T : IEvent
    {
        public async Task HandleAsync(IMessageContext<T> context, CancellationToken token)
        {
            var current = DeliveryInfo.Current.ShouldNotBeNull();
            probe.Original ??= current;
            if (context is IMessageContext<CompleteImmediately> terminal)
            {
                // Earlier attempts have ended, even though the ambient message ID matches.
                probe.Forwarded.ShouldAllBe(previous => DeliveryInfo.ForContext(previous) == null);
                probe.Forwarded.Add(terminal);
            }

            Task work;
            using (ExecutionContext.SuppressFlow())
            {
                work = Task.Run(() =>
                {
                    DeliveryInfo.Current.ShouldBeNull();
                    DeliveryInfo.ForContext(context).ShouldBeSameAs(current);
                    if (context is IMessageContext<CompleteImmediately> forwarded)
                    {
                        DeliveryInfo.ForContext((IMessageContext<IEvent>)forwarded).ShouldBeSameAs(current);
                    }
                    return inner.HandleAsync(context, token);
                }, token);
            }

            await work;
        }
    }

    public sealed record Open(int Generation) : IEvent;
    public sealed record Close : IEvent;
    public sealed record Abandon : IEvent;
    public sealed record Update : IEvent;
    public sealed record CompleteImmediately(bool Cancel) : IEvent;
    public sealed record Notice(string Status) : IEvent;

    public sealed class State
    {
        public int Generation { get; set; }
        public int Value { get; set; }
    }

    public sealed class Workflow(Probe probe) : IStartSagaHandler<State, Open>, IEndSagaHandler<State, Close>,
        ICancelSagaHandler<State, Abandon>, IContinueSagaHandler<State, Update>, IStartSagaHandler<State, CompleteImmediately>
    {
        public Task HandleAsync(ISagaContext<State, Open> context, CancellationToken token)
        {
            context.State.Generation = context.Message.Generation;
            return Task.CompletedTask;
        }

        public Task HandleAsync(ISagaContext<State, Close> context, CancellationToken token) => Task.CompletedTask;

        public async Task HandleAsync(ISagaContext<State, Abandon> context, CancellationToken token)
        {
            probe.CancellationAttempts.Add(context.State.Generation);
            if (probe.Entered.TrySetResult())
            {
                await probe.Release.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                throw new IOException("Failed before saving the cancellation.");
            }
        }

        public async Task HandleAsync(ISagaContext<State, Update> context, CancellationToken token)
        {
            probe.ValuesAtEntry.Add(context.State.Value);
            context.State.Value += probe.ValuesAtEntry.Count;
            await context.PublishAsync(new Notice($"updated {context.State.Value}"), token);
            if (probe.ValuesAtEntry.Count == 1)
            {
                throw new IOException("Failed after buffering a notice.");
            }
        }

        public Task HandleAsync(ISagaContext<State, CompleteImmediately> context, CancellationToken token)
        {
            probe.Starts.Add(context.MessageId);
            if (context.Message.Cancel)
            {
                context.Cancel();
            }
            else
            {
                context.Finish();
            }

            return context.PublishAsync(new Notice(context.IsCancelled ? "cancelled" : "finished"), token);
        }
    }

    public sealed class LaterSubscriber(Probe probe, ISagaStateStore store) : IEventHandler<CompleteImmediately>
    {
        public async Task HandleAsync(IMessageContext<CompleteImmediately> context, CancellationToken token)
        {
            probe.SubscriberAttempts.Add(context.MessageId);
            probe.SubscriberSawDeletedRecord.Add(await store.FindAsync("workflow", "key", token) is null);
            if (probe.SubscriberAttempts.Count == 1)
            {
                throw new IOException("Replay this event after the saga committed.");
            }
        }
    }

    public sealed class Probe : IEventHandler<Notice>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<int> CancellationAttempts { get; } = new();
        public List<int> ValuesAtEntry { get; } = new();
        public List<string> Starts { get; } = new();
        public List<string> SubscriberAttempts { get; } = new();
        public List<bool> SubscriberSawDeletedRecord { get; } = new();
        public List<string> Delivered { get; } = new();
        public List<IMessageContext<IEvent>> Forwarded { get; } = new();
        public DeliveryInfo? Original { get; set; }
        public bool FailNotice { get; set; }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            if (FailNotice)
            {
                throw new InvalidOperationException("Leave this notice pending for recovery.");
            }
            Delivered.Add(context.Message.Status);
            return Task.CompletedTask;
        }
    }
}
