using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class MixedSubscriberReceiptTests
{
    [Theory]
    [AutoData]
    public async Task ADecoratedSagaCommandCanDrainItsPendingSendBehindAnInboxReceipt(string messageId)
    {
        var recorder = new Recorder();
        await using var provider = BuildDecoratedCommandReceiver(recorder);
        var scenario = new DecoratedCommandScenario(provider, recorder);

        this.Given(_ => scenario.GivenTheFirstDeliveryLeftAPendingReservation(messageId))
            .When(_ => scenario.WhenTheCommandIsRedelivered(messageId))
            .Then(_ => scenario.ThenThePendingReservationShouldBeSentWithItsOriginalId())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false, false)]
    [InlineAutoData(false, true, false)]
    [InlineAutoData(true, false, false)]
    [InlineAutoData(true, true, false)]
    [InlineAutoData(false, false, true)]
    [InlineAutoData(true, false, true)]
    public async Task UnreadableRedelivery_RecoversOnlyTheSavedSagaSend(bool useOutbox, bool command, bool hideLookup, string messageId)
    {
        var recorder = new Recorder();
        await using var provider = command ? BuildDecoratedCommandReceiver(recorder, useOutbox)
            : Build(recorder, useOutbox, hideLookup: hideLookup);
        var scenario = new BrokerReceiptScenario(provider, recorder, command);

        this.Given(_ => scenario.GivenACommittedDeliveryWithAPendingSend(messageId))
            .When(_ => scenario.WhenTheReceiverCannotReadThisMessageVersion())
            .Then(_ => scenario.ThenRecoveryShouldSkipDeserializationAndCallbacks())
            .And(_ => scenario.ThenTheSavedSendShouldKeepItsIdentity())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public async Task UnreadableNewDelivery_RejectsWithoutConsumingTheId(bool useOutbox, bool command, string messageId)
    {
        var recorder = new Recorder { FailuresRemaining = 0 };
        await using var provider = command ? BuildDecoratedCommandReceiver(recorder, useOutbox) : Build(recorder, useOutbox);
        var scenario = new BrokerReceiptScenario(provider, recorder, command);

        this.Given(_ => scenario.GivenANewDelivery(messageId))
            .When(_ => scenario.WhenTheReceiverCannotReadThisMessageVersion())
            .And(_ => scenario.WhenACompatibleReceiverGetsTheSameDelivery())
            .Then(_ => scenario.ThenTheUnreadableDeliveryShouldBeRejectedWithoutCallingHandlers())
            .And(_ => scenario.ThenTheCompatibleReceiverShouldRunTheHandlersOnce())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public async Task CancellationDuringDeserialization_SkipsCallbacksAndReleasesTheReceipt(bool useOutbox, bool command, string messageId)
    {
        var recorder = new Recorder { FailuresRemaining = 0 };
        await using var provider = command ? BuildDecoratedCommandReceiver(recorder, useOutbox) : Build(recorder, useOutbox);
        var scenario = new BrokerReceiptScenario(provider, recorder, command);

        this.Given(_ => scenario.GivenANewDelivery(messageId))
            .When(_ => scenario.WhenTheDeliveryIsCancelledDuringDeserialization())
            .And(_ => scenario.WhenACompatibleReceiverGetsTheSameDelivery())
            .Then(_ => scenario.ThenCancellationShouldPreventCallbacks())
            .And(_ => scenario.ThenTheCompatibleReceiverShouldRunTheHandlersOnce())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false, false)]
    [InlineAutoData(false, false, true)]
    [InlineAutoData(false, true, false)]
    [InlineAutoData(false, true, true)]
    [InlineAutoData(true, false, false)]
    [InlineAutoData(true, false, true)]
    [InlineAutoData(true, true, false)]
    [InlineAutoData(true, true, true)]
    public async Task AReplicaCommittingDuringDeserialization_WinsTheReservation(
        bool useOutbox, bool command, bool unreadable, string messageId)
    {
        var recorder = new Recorder();
        await using var provider = command ? BuildDecoratedCommandReceiver(recorder, useOutbox) : Build(recorder, useOutbox);
        var scenario = new BrokerReceiptScenario(provider, recorder, command);

        this.Given(_ => scenario.GivenANewDelivery(messageId))
            .When(_ => scenario.WhenAnotherReceiverCommitsDuringTheRead(unreadable))
            .Then(_ => scenario.ThenTheLosingReceiverShouldOnlyRecoverThePendingSend())
            .And(_ => scenario.ThenTheSavedSendShouldKeepItsIdentity())
            .BDDfy();
    }

    private sealed class BrokerReceiptScenario(IServiceProvider provider, Recorder recorder, bool command)
    {
        private readonly ISagaStateStore _store = provider.GetRequiredService<ISagaStateStore>();
        private readonly DeliverySerializer _unsupported = new(() => throw new InvalidOperationException("Unsupported version"));
        private readonly string[] _firstSteps = command
            ? new[] { "decorator", "reserve" }
            : new[] { "before", "saga", "reserve", "after" };
        private MessageEnvelope _delivery = null!;
        private ReceiveResult _result = null!;
        private ReceiveResult _retry = null!;
        private Exception? _cancellation;
        private int _callsBeforeRetry;
        private int _reads;
        private string _sendId = null!;

        public void GivenANewDelivery(string id)
        {
            var body = command ? JsonSerializer.SerializeToUtf8Bytes(new Submit())
                : JsonSerializer.SerializeToUtf8Bytes(new Submitted("one", false));
            _delivery = new MessageEnvelope(id, "urn:orders", "input", DateTimeOffset.UtcNow,
                "application/json", "conversation", null, body);
        }

        public async Task GivenACommittedDeliveryWithAPendingSend(string id)
        {
            GivenANewDelivery(id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await CommitWithPendingSendAsync(timeout.Token);
        }

        private async Task CommitWithPendingSendAsync(CancellationToken token)
        {
            (await ReceiveAsync(new SystemTextJsonMessageSerializer(), token)).IsHandled.ShouldBeTrue();
            recorder.Steps.ShouldBe(_firstSteps);
            _sendId = recorder.CommandIds.ShouldHaveSingleItem();
            (await FindSagaAsync()).UnsentMessages.ShouldNotBeNull().ShouldContain(_sendId, Case.Sensitive);
        }

        public async Task WhenTheReceiverCannotReadThisMessageVersion() => _result = await ReceiveAsync(_unsupported);

        public async Task WhenTheDeliveryIsCancelledDuringDeserialization()
        {
            using var stopping = new CancellationTokenSource();
            _cancellation = await Record.ExceptionAsync(() => ReceiveAsync(new DeliverySerializer(stopping.CancelAsync), stopping.Token));
        }

        public async Task WhenAnotherReceiverCommitsDuringTheRead(bool unreadable)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serializer = new DeliverySerializer(async () =>
            {
                reading.TrySetResult();
                await resume.Task.WaitAsync(timeout.Token);
                if (unreadable)
                {
                    throw new InvalidOperationException("Unsupported version");
                }
            });

            var first = ReceiveAsync(serializer, timeout.Token);
            try
            {
                await reading.Task.WaitAsync(timeout.Token);
                await CommitWithPendingSendAsync(timeout.Token);
            }
            finally
            {
                resume.TrySetResult();
                _result = await first;
            }
            _reads = serializer.Reads;
        }

        public void ThenCancellationShouldPreventCallbacks()
        {
            _cancellation.ShouldBeAssignableTo<OperationCanceledException>();
            _callsBeforeRetry.ShouldBe(0);
        }

        public async Task WhenACompatibleReceiverGetsTheSameDelivery()
        {
            _callsBeforeRetry = recorder.Steps.Count;
            _retry = await ReceiveAsync(new SystemTextJsonMessageSerializer());
        }

        public async Task ThenRecoveryShouldSkipDeserializationAndCallbacks()
        {
            _unsupported.Reads.ShouldBe(0);
            await AssertOnlyRecoveryRanAsync();
        }

        public async Task ThenTheLosingReceiverShouldOnlyRecoverThePendingSend()
        {
            _reads.ShouldBe(1);
            await AssertOnlyRecoveryRanAsync();
        }

        private async Task AssertOnlyRecoveryRanAsync()
        {
            _result.IsHandled.ShouldBeTrue();
            recorder.Steps.ShouldBe(_firstSteps.Append("reserve"));
            var saga = await FindSagaAsync();
            saga.UnsentMessages.ShouldBeNull();
            JsonSerializer.Deserialize<State>(saga.State!)!.Runs.ShouldBe(1);
        }

        public void ThenTheSavedSendShouldKeepItsIdentity()
        {
            recorder.CommandIds.ShouldBe(new[] { _sendId, _sendId });
            recorder.CausationIds.ShouldBe(new[] { _delivery.Id, _delivery.Id });
            recorder.Reservations.ShouldHaveSingleItem().ShouldBe("one");
        }

        public void ThenTheUnreadableDeliveryShouldBeRejectedWithoutCallingHandlers()
        {
            _result.IsHandled.ShouldBeFalse();
            _result.RejectionReason.ShouldNotBeNull().ShouldContain("Unsupported version", Case.Sensitive);
            _unsupported.Reads.ShouldBe(1);
            _callsBeforeRetry.ShouldBe(0);
        }

        public void ThenTheCompatibleReceiverShouldRunTheHandlersOnce()
        {
            _retry.IsHandled.ShouldBeTrue();
            recorder.Steps.ShouldBe(_firstSteps);
            recorder.CausationIds.ShouldHaveSingleItem().ShouldBe(_delivery.Id);
            recorder.Reservations.ShouldHaveSingleItem().ShouldBe("one");
        }

        private Task<ReceiveResult> ReceiveAsync(IMessageSerializer serializer, CancellationToken token = default) =>
            new ReceivedMessageProcessor(new Dictionary<string, Type> { ["input"] = command ? typeof(Submit) : typeof(Submitted) },
                serializer, provider.GetRequiredService<HandlerRunner>()).ProcessAsync(_delivery, token);

        private async Task<StoredSagaState> FindSagaAsync() =>
            (await _store.FindAsync(command ? "command" : "checkout", "one")).ShouldNotBeNull();
    }

    private sealed class DeliverySerializer(Func<Task> onRead) : IMessageSerializer
    {
        public int Reads { get; private set; }
        public string ContentType => "application/json";

        public Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
        {
            Reads++;
            var message = await new SystemTextJsonMessageSerializer().DeserializeAsync(data, messageType, cancellationToken);
            await onRead();
            return message;
        }
    }

    private static ServiceProvider BuildDecoratedCommandReceiver(Recorder recorder, bool useOutbox = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICommandHandler<Reserve>>(recorder);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Submit>();
                direct.Send<Reserve>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<CommandSaga, State>().Named("command").StartsWith<Submit>(_ => "one");
            });
            UseReceiptsFor<Submit>(routes, useOutbox);
        });
        var adapter = services.Single(d => d.ServiceType == typeof(ICommandHandler<Submit>));
        services.Remove(adapter);
        services.AddTransient<ICommandHandler<Submit>>(provider => new CommandDecorator(recorder,
            (ICommandHandler<Submit>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class DecoratedCommandScenario(IServiceProvider provider, Recorder recorder)
    {
        private readonly ISagaStateStore _store = provider.GetRequiredService<ISagaStateStore>();
        private readonly ICommandRouter _router = provider.GetRequiredService<ICommandRouter>();

        public async Task GivenTheFirstDeliveryLeftAPendingReservation(string messageId)
        {
            await SendAsync(messageId);
            (await _store.FindAsync("command", "one"))!.UnsentMessages.ShouldNotBeNull();
        }

        public Task WhenTheCommandIsRedelivered(string messageId) => SendAsync(messageId);

        public async Task ThenThePendingReservationShouldBeSentWithItsOriginalId()
        {
            (await _store.FindAsync("command", "one"))!.UnsentMessages.ShouldBeNull();
            recorder.Steps.ShouldBe(new[] { "decorator", "reserve", "reserve" });
            recorder.CommandIds.Distinct().ShouldHaveSingleItem();
        }

        private async Task SendAsync(string messageId)
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(messageId, "conversation", null));
            await _router.SendAsync(new Submit());
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RedeliverySkipsOrdinarySubscribersButRetriesTheSavedSagaCommand(
        bool useOutbox, bool viaBroker, bool terminal)
    {
        var recorder = new Recorder();
        // Build the provider without starting any hosted resender.
        await using var provider = Build(recorder, useOutbox);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var submitted = new Submitted("order-1", terminal);
        var envelope = new MessageEnvelope("submitted-1", "urn:orders", "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(submitted));
        var cache = new HandledCache();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);

        async Task DeliverAsync()
        {
            if (viaBroker)
            {
                Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
                return;
            }

            using var identity = MessageScope.BeginSendingAs(new MessageMetadata(envelope.Id, envelope.CorrelationId, null));
            await provider.GetRequiredService<IEventRouter>().PublishAsync(submitted);
        }

        await DeliverAsync();

        var firstDelivery = new[] { "before", "saga", "reserve", "after" };
        Assert.Equal(firstDelivery, recorder.Steps);
        var commandId = Assert.Single(recorder.CommandIds);
        Assert.NotEqual(envelope.Id, commandId);
        var pending = await store.FindAsync("checkout", submitted.OrderId);
        Assert.NotNull(pending);
        Assert.Equal(terminal, pending.State is null);
        Assert.NotNull(pending.UnsentMessages);
        Assert.Contains(commandId, pending.UnsentMessages);

        // Even a cache entry left by a previous deployment must not hide pending saga work.
        cache.Handled = true;
        await DeliverAsync();

        var drained = await store.FindAsync("checkout", submitted.OrderId);
        if (terminal)
        {
            Assert.Null(drained);
        }
        else
        {
            Assert.NotNull(drained);
            Assert.Null(drained.UnsentMessages);
            Assert.Equal(1, JsonSerializer.Deserialize<State>(drained.State!)!.Runs);
            await DeliverAsync();
        }

        Assert.Equal(firstDelivery.Append("reserve"), recorder.Steps);
        Assert.Equal(new[] { commandId, commandId }, recorder.CommandIds);
        Assert.Equal(new[] { envelope.Id, envelope.Id }, recorder.CausationIds);
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
        Assert.Equal(0, cache.Reads);
        Assert.Equal(0, cache.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoratedEventRecoversOnlySavedMessagesAfterTheOrdinaryReceiptCommits(bool useOutbox)
    {
        var recorder = new Recorder();
        await using var provider = Build(recorder, useOutbox, decorate: true);
        var cache = new HandledCache();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), cache);
        var submitted = new Submitted("decorated", true);
        var envelope = new MessageEnvelope("submitted-4", "urn:orders", "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(submitted));

        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        var store = provider.GetRequiredService<ISagaStateStore>();
        Assert.NotNull((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        cache.Handled = true;
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        // A duplicate cannot bypass the decorator to start a new saga after deletion.
        Assert.True((await receiver.ProcessAsync(envelope)).IsHandled);
        Assert.Equal(new[] { "before", "decorator", "saga", "reserve", "after", "reserve" }, recorder.Steps);
        Assert.Single(recorder.CommandIds.Distinct());
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoratedRecoveryDoesNotDrainANewerSagaWithTheSameKeyAndADifferentProducer(bool useOutbox)
    {
        var recorder = new Recorder { FailuresRemaining = 0 };
        await using var provider = Build(recorder, useOutbox, decorate: true);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var receiver = new ReceivedMessageProcessor(
            new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        var submitted = new Submitted("reused-key", true);
        var data = JsonSerializer.SerializeToUtf8Bytes(submitted);
        MessageEnvelope From(string source) => new("same-id", source, "submitted", DateTimeOffset.UtcNow,
            "application/json", "conversation", null, data);

        Assert.True((await receiver.ProcessAsync(From("urn:first"))).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        recorder.FailuresRemaining = 1;
        Assert.True((await receiver.ProcessAsync(From("urn:second"))).IsHandled);
        var pending = (await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages;
        Assert.NotNull(pending);

        Assert.True((await receiver.ProcessAsync(From("urn:first"))).IsHandled);
        Assert.Equal(pending, (await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        Assert.Equal(2, recorder.CommandIds.Count);
        Assert.True((await receiver.ProcessAsync(From("urn:second"))).IsHandled);
        Assert.Null(await store.FindAsync("checkout", submitted.OrderId));
        Assert.Equal(3, recorder.CommandIds.Count);
        Assert.Equal(recorder.CommandIds[1], recorder.CommandIds[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherFailureDuringRedeliveryKeepsTheSagaPendingAndTheOrdinaryReceiptCommitted(bool useOutbox)
    {
        var recorder = new Recorder { FailuresRemaining = 2 };
        await using var provider = Build(recorder, useOutbox);
        var store = provider.GetRequiredService<ISagaStateStore>();
        var router = provider.GetRequiredService<IEventRouter>();
        var submitted = new Submitted("order-2", false);
        async Task DeliverAsync()
        {
            using var identity = MessageScope.BeginSendingAs(new MessageMetadata("submitted-2", "conversation", null));
            await router.PublishAsync(submitted);
        }

        await DeliverAsync();
        await Assert.ThrowsAsync<IOException>(DeliverAsync);
        Assert.NotNull((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        await DeliverAsync();

        Assert.Null((await store.FindAsync("checkout", submitted.OrderId))!.UnsentMessages);
        Assert.Equal(new[] { "before", "saga", "reserve", "after", "reserve", "reserve" }, recorder.Steps);
        Assert.Single(recorder.CommandIds.Distinct());
        Assert.Equal(submitted.OrderId, Assert.Single(recorder.Reservations));
    }

    [Theory]
    [AutoData]
    public async Task AnOutboxEventWithoutASagaStillUsesTheBrokerCache(string messageId, string orderId)
    {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "ordinary"));
        services.AddRoute66(routes => routes.UseOutbox(options => options.UseInMemoryStore()));
        await using var provider = services.BuildServiceProvider();
        var scenario = new CachedEventScenario(provider.GetRequiredService<HandlerRunner>(), recorder);

        this.Given(_ => scenario.GivenAnOrderSubmission(messageId, orderId))
            .When(_ => scenario.WhenTheBrokerDeliversItTwice())
            .Then(_ => scenario.ThenBothDeliveriesShouldBeHandled())
            .And(_ => scenario.ThenTheCacheShouldSuppressTheSecondDelivery())
            .BDDfy();
    }

    private sealed class CachedEventScenario(HandlerRunner runner, Recorder recorder)
    {
        private readonly HandledCache _cache = new();
        private MessageEnvelope _envelope = null!;
        private bool _firstHandled;
        private bool _secondHandled;

        public void GivenAnOrderSubmission(string messageId, string orderId)
        {
            _envelope = new MessageEnvelope(messageId, "urn:orders", "submitted", DateTimeOffset.UtcNow,
                "application/json", "conversation", null, JsonSerializer.SerializeToUtf8Bytes(new Submitted(orderId, false)));
        }

        public async Task WhenTheBrokerDeliversItTwice()
        {
            var receiver = new ReceivedMessageProcessor(
                new Dictionary<string, Type> { ["submitted"] = typeof(Submitted) },
                new SystemTextJsonMessageSerializer(), runner, _cache);
            _firstHandled = (await receiver.ProcessAsync(_envelope)).IsHandled;
            _secondHandled = (await receiver.ProcessAsync(_envelope)).IsHandled;
        }

        public void ThenBothDeliveriesShouldBeHandled()
        {
            _firstHandled.ShouldBeTrue();
            _secondHandled.ShouldBeTrue();
        }

        public void ThenTheCacheShouldSuppressTheSecondDelivery()
        {
            _cache.Reads.ShouldBe(2);
            _cache.Writes.ShouldBe(1);
            recorder.Steps.ShouldHaveSingleItem().ShouldBe("ordinary");
        }
    }

    private static ServiceProvider Build(Recorder recorder, bool useOutbox, bool decorate = false, bool hideLookup = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddSingleton<ICommandHandler<Reserve>>(recorder);
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "before"));
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Publish<Submitted>();
                direct.Send<Reserve>();
            });
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<Checkout, State>().Named("checkout").StartsWith<Submitted>(message => message.OrderId);
            });
            UseReceiptsFor<Submitted>(routes, useOutbox, hideLookup);
        });
        if (decorate)
        {
            var adapter = services.Last(d => d.ServiceType == typeof(IEventHandler<Submitted>));
            services.Remove(adapter);
            services.AddTransient<IEventHandler<Submitted>>(provider => new Decorator(recorder,
                (IEventHandler<Submitted>)ActivatorUtilities.CreateInstance(provider, adapter.ImplementationType!)));
            // A later registration sees only the decorator's public interface.
            services.AddRoute66(_ => { });
        }
        services.AddSingleton<IEventHandler<Submitted>>(new Subscriber(recorder, "after"));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static void UseReceiptsFor<T>(Route66Builder routes, bool useOutbox, bool hideLookup = false) where T : IMessage
    {
        if (useOutbox)
        {
            routes.UseOutbox(options =>
            {
                options.For<T>();
                if (hideLookup)
                {
                    options.UseStore(new OutboxWithoutLookup());
                }
                else
                {
                    options.UseInMemoryStore();
                }
            });
        }
        else
        {
            routes.UseInbox(options =>
            {
                options.For<T>();
                if (hideLookup)
                {
                    options.UseStore(new InboxWithoutLookup());
                }
                else
                {
                    options.UseInMemoryStore();
                }
            });
        }
    }

    // These decorators deliberately expose only the original store contracts.
    private sealed class InboxWithoutLookup : IInboxStore
    {
        private readonly InMemoryInboxStore _store = new();
        public Task InitializeAsync(CancellationToken token) => _store.InitializeAsync(token);
        public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
            _store.BeginAsync(owner, id, token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
            _store.PurgeAsync(owner, retention, maxCount, token);
    }

    private sealed class OutboxWithoutLookup : IOutboxStore
    {
        private readonly InMemoryOutboxStore _store = new();
        public Task InitializeAsync(CancellationToken token) => _store.InitializeAsync(token);
        public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
            _store.BeginAsync(owner, id, token);
        public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token) =>
            _store.ClaimAsync(owner, id, leaseDuration, token);
        public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token) =>
            _store.AdvanceAsync(batch, nextIndex, completed, token);
        public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token) =>
            _store.DeferAsync(batch, delay, token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
            _store.PurgeAsync(owner, retention, maxCount, token);
    }

    public sealed record Submitted(string OrderId, bool Terminal) : IEvent;
    public sealed record Submit : ICommand;
    public sealed record Reserve(string OrderId) : ICommand;
    public sealed class State
    {
        public int Runs { get; set; }
    }

    public sealed class CommandSaga : IStartSagaHandler<State, Submit>
    {
        public Task HandleAsync(ISagaContext<State, Submit> context, CancellationToken token)
        {
            context.State.Runs++;
            return context.SendAsync(new Reserve("one"), token);
        }
    }

    private sealed class CommandDecorator(Recorder recorder, ICommandHandler<Submit> inner) : ICommandHandler<Submit>
    {
        public Task HandleAsync(IMessageContext<Submit> context, CancellationToken token)
        {
            recorder.Steps.Add("decorator");
            return inner.HandleAsync(context, token);
        }
    }

    private sealed class Decorator(Recorder recorder, IEventHandler<Submitted> inner) : IEventHandler<Submitted>
    {
        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add("decorator");
            // A wrapper has only the public context fields. The original producer
            // source must still distinguish broker deliveries with the same ID.
            var metadata = new MessageMetadata(context.MessageId, context.CorrelationId, context.CausationId);
            return inner.HandleAsync(new MessageContext<Submitted>(context.Message, metadata, context), token);
        }
    }

    private sealed class Subscriber(Recorder recorder, string name) : IEventHandler<Submitted>
    {
        public Task HandleAsync(IMessageContext<Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add(name);
            return Task.CompletedTask;
        }
    }

    public sealed class Checkout(Recorder recorder) : IStartSagaHandler<State, Submitted>
    {
        public Task HandleAsync(ISagaContext<State, Submitted> context, CancellationToken token)
        {
            recorder.Steps.Add("saga");
            context.State.Runs++;
            if (context.Message.Terminal)
            {
                context.Finish();
            }

            return context.SendAsync(new Reserve(context.Message.OrderId), token);
        }
    }

    public sealed class Recorder : ICommandHandler<Reserve>
    {
        public int FailuresRemaining { get; set; } = 1;
        public List<string> Steps { get; } = new();
        public List<string> CommandIds { get; } = new();
        public List<string?> CausationIds { get; } = new();
        public List<string> Reservations { get; } = new();

        public Task HandleAsync(IMessageContext<Reserve> context, CancellationToken token)
        {
            Steps.Add("reserve");
            CommandIds.Add(context.MessageId);
            CausationIds.Add(context.CausationId);
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("Reservation failed after the saga saved.");
            }

            Reservations.Add(context.Message.OrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class HandledCache : IHandledMessageStore
    {
        public bool Handled { get; set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Handled);
        }

        public Task RememberAsync(string messageId, CancellationToken cancellationToken)
        {
            Writes++;
            Handled = true;
            return Task.CompletedTask;
        }
    }
}
