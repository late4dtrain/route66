using System.Diagnostics.Metrics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class IndependentHandlerReceiptTests
{
    [Theory]
    [InlineAutoData(false, false, false)]
    [InlineAutoData(true, false, false)]
    [InlineAutoData(false, true, false)]
    [InlineAutoData(true, true, false)]
    [InlineAutoData(false, false, true)]
    [InlineAutoData(true, false, true)]
    [InlineAutoData(false, true, true)]
    [InlineAutoData(true, true, true)]
    public void RemovingASubscriberOrDecoratorPreservesTheReceipt(bool outbox, bool command, bool broker, string id)
    {
        var scenario = new Scenario(outbox, command, broker);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenOnlyTheIndependentHandlerRemains(id))
            .Then(_ => scenario.ThenTheDuplicateWasSkipped(id))
            .And(_ => scenario.AndFreshWorkHasNoOrdinaryReceipt(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void AnOrdinaryCommandFactoryStillReportsAnInboxDuplicate(bool broker, string id)
    {
        var scenario = new Scenario(outbox: false, command: true, broker, factory: true);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenTheOrdinaryFactoryRemains(id))
            .Then(_ => scenario.ThenTheDuplicateWasSkipped(id))
            .And(_ => scenario.AndOneInboxDuplicateWasRecorded())
            .And(_ => scenario.AndEachDeliveryWasProbedOnce())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void AnIndependentCommandFactoryNeverAcquiresAnOrdinaryReceipt(bool outbox, bool broker, string id)
    {
        var scenario = new Scenario(outbox, command: true, broker, factory: true);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenOnlyTheIndependentHandlerRemains(id))
            .Then(_ => scenario.ThenTheDuplicateWasSkipped(id))
            .And(_ => scenario.AndFreshWorkHasNoOrdinaryReceipt(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void CacheHitsAndUnselectedEventsNeedNoStore(bool outbox, bool selected, string id)
    {
        var scenario = new CachedDelivery();
        this.Given(_ => scenario.GivenAStoreThatCannotBeResolved(outbox, selected))
            .When(_ => scenario.WhenReceivingAnEvent(selected, id))
            .Then(_ => scenario.ThenOnlyUnselectedWorkRan(selected))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("typed")]
    [InlineAutoData("late")]
    [InlineAutoData("generic")]
    public void IndependentCommandsDoNotReserveEvenWithoutReadOnlyLookup(string registration, string id)
    {
        var scenario = new ReservationOnly();
        this.Given(_ => scenario.GivenAnIndependentCommand(registration))
            .When(_ => scenario.WhenDeliveringTwice(id))
            .Then(_ => scenario.ThenNeitherCallReservedAnId(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false, false)]
    [InlineAutoData(true, false, false)]
    [InlineAutoData(false, true, false)]
    [InlineAutoData(true, true, false)]
    [InlineAutoData(false, false, true)]
    [InlineAutoData(true, false, true)]
    [InlineAutoData(false, true, true)]
    [InlineAutoData(true, true, true)]
    public void OnlyCommittedIdentitiesCanBypassDecoding(bool outbox, bool command, bool ordinary, string id)
    {
        var scenario = new Scenario(outbox, command, broker: true);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenBothPayloadsAreUnreadable(id, ordinary))
            .Then(_ => scenario.ThenOnlyTheDuplicateWasAccepted(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void RemovingTheLastOptionalSubscriberPreservesCommittedReceipts(bool outbox, string id)
    {
        var scenario = new Scenario(outbox, command: false, broker: true);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenNoSubscribersRemain(id))
            .Then(_ => scenario.ThenOnlyTheDuplicateWasAccepted(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void CancellationDuringACommittedProbeStopsDispatch(bool command, bool factory, string id)
    {
        var scenario = new Scenario(outbox: false, command, broker: true, factory);
        this.Given(_ => scenario.GivenAnOrdinaryCommit(id))
            .When(_ => scenario.WhenTheReceiptLookupCancelsTheDelivery(id))
            .Then(_ => scenario.ThenCancellationWins(id))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(true, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, true)]
    public async Task ConcurrentCommitWinsEvenIfTheFirstReaderFails(bool outbox, bool command, string id)
    {
        var scenario = new Scenario(outbox, command, broker: true);
        await scenario.WhenAReplicaCommitsDuringDecoding(id);
        scenario.ThenTheDuplicateWasSkipped(id);
    }

    private sealed class RacingReader(Func<Task> commit) : IMessageSerializer
    {
        public string ContentType => "application/json";
        public Task<string> SerializeAsync<T>(T message, CancellationToken token) => throw new NotSupportedException();

        public async Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken token)
        {
            await commit();
            throw new FormatException("Retired reader.");
        }
    }

    private sealed record Notice : IEvent;
    private sealed record Start : ICommand;

    private sealed class CachedDelivery : IHandledMessageStore
    {
        private readonly ServiceCollection _services = new();
        private readonly Independent _handler = new();
        private int _reads;

        public void GivenAStoreThatCannotBeResolved(bool outbox, bool selected)
        {
            _services.AddSingleton<IEventHandler<Notice>>(_handler);
            _services.AddRoute66(routes =>
            {
                if (outbox)
                {
                    routes.UseOutbox(o =>
                    {
                        if (!selected)
                        {
                            o.For<Start>();
                        }
                        o.UseStore(_ => throw new InvalidOperationException("Unexpected store resolution."));
                    });
                }
                else
                {
                    routes.UseInbox(o =>
                    {
                        if (!selected)
                        {
                            o.For<Start>();
                        }
                        o.UseStore(_ => throw new InvalidOperationException("Unexpected store resolution."));
                    });
                }
            });
        }

        public async Task WhenReceivingAnEvent(bool selected, string id)
        {
            await using var provider = _services.BuildServiceProvider(true);
            var receiver = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["input"] = typeof(Notice) },
                new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), selected ? this : null);
            var envelope = new MessageEnvelope(id, "urn:sender", "input", DateTimeOffset.UtcNow,
                "application/json", "conversation", null, selected ? "{"u8.ToArray() : "{}"u8.ToArray());
            (await receiver.ProcessAsync(envelope)).IsHandled.ShouldBeTrue();
        }

        public void ThenOnlyUnselectedWorkRan(bool selected)
        {
            _reads.ShouldBe(selected ? 1 : 0);
            _handler.Calls.Count.ShouldBe(selected ? 0 : 1);
        }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken)
        {
            _reads++;
            return Task.FromResult(true);
        }

        public Task RememberAsync(string messageId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class GenericHandler<T>(Independent handler) : ICommandHandler<T>, IIndependentHandler where T : ICommand
    {
        public Task HandleAsync(IMessageContext<T> context, CancellationToken token)
        {
            handler.Calls.Add(context.MessageId);
            return Task.CompletedTask;
        }
    }

    private sealed class ReservationOnly : IInboxStore
    {
        private readonly ServiceCollection _services = new();
        private readonly Independent _handler = new();
        private int _reservations;

        public void GivenAnIndependentCommand(string registration)
        {
            _services.AddSingleton(_handler);
            if (registration == "typed")
            {
                Func<IServiceProvider, Independent> factory = _ => _handler;
                _services.AddTransient<ICommandHandler<Start>>(factory);
            }
            if (registration == "generic")
            {
                _services.AddTransient(typeof(ICommandHandler<>), typeof(GenericHandler<>));
            }
            _services.AddRoute66(routes => routes.UseInbox(o => o.UseStore(this)));
            if (registration == "late")
            {
                _services.AddSingleton<ICommandHandler<Start>>(_handler);
            }
        }

        public async Task WhenDeliveringTwice(string id)
        {
            await using var provider = _services.BuildServiceProvider(true);
            var runner = provider.GetRequiredService<HandlerRunner>();
            var metadata = new MessageMetadata(id, "conversation", null);
            await runner.RunCommandHandlerAsync(new Start(), metadata);
            await runner.RunCommandHandlerAsync(new Start(), metadata);
        }

        public void ThenNeitherCallReservedAnId(string id)
        {
            _reservations.ShouldBe(0);
            _handler.Calls.ShouldBe(new[] { id, id });
        }

        public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
        {
            _reservations++;
            return Task.FromResult<IInboxTransaction?>(null);
        }

        public Task InitializeAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Independent : IEventHandler<Notice>, ICommandHandler<Start>, IIndependentHandler
    {
        public List<string> Calls { get; } = new();

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token) => RecordAsync(context.MessageId);
        public Task HandleAsync(IMessageContext<Start> context, CancellationToken token) => RecordAsync(context.MessageId);

        private Task RecordAsync(string id)
        {
            Calls.Add(id);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingInbox : IInboxStore, IInboxReceiptLookup
    {
        private readonly InMemoryInboxStore _inner = new();
        public int Lookups { get; private set; }
        public int Reservations { get; private set; }
        public Action? AfterLookup { get; set; }

        public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
        {
            Lookups++;
            var lookup = _inner.IsCommittedAsync(owner, id, token);
            AfterLookup?.Invoke();
            return lookup;
        }

        public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
        {
            Reservations++;
            return _inner.BeginAsync(owner, id, token);
        }

        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);
        public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
            _inner.PurgeAsync(owner, retention, maxCount, token);
    }

    private sealed class Scenario(bool outbox, bool command, bool broker, bool factory = false) : IEventHandler<Notice>, ICommandHandler<Start>
    {
        private readonly CountingInbox _inbox = new();
        private readonly InMemoryOutboxStore _outbox = new();
        private readonly Independent _independent = new();
        private int _ordinaryCalls;
        private string? _skipReason;
        private Exception? _failure;
        private bool _duplicate;
        private bool _fresh;

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            _ordinaryCalls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<Start> context, CancellationToken token)
        {
            _ordinaryCalls++;
            return _independent.HandleAsync(context, token);
        }

        public async Task GivenAnOrdinaryCommit(string id)
        {
            await using var original = Build(ordinary: true);
            (await DeliverAsync(original, id)).ShouldBeTrue();
            _ordinaryCalls.ShouldBe(1);
            _independent.Calls.ShouldBe(new[] { id });
        }

        public async Task WhenOnlyTheIndependentHandlerRemains(string id)
        {
            await using var updated = Build(ordinary: false);
            _duplicate = await DeliverAsync(updated, id);
        }

        public async Task WhenTheOrdinaryFactoryRemains(string id)
        {
            await using var updated = Build(ordinary: true);
            using var skipped = new MetricCollector<long>(updated.GetRequiredService<IMeterFactory>(),
                Route66Telemetry.MeterName, "route66.skipped_messages");
            _duplicate = await DeliverAsync(updated, id);
            _skipReason = skipped.GetMeasurementSnapshot().SingleOrDefault()?.Tags["route66.skip_reason"] as string;
        }

        public void AndOneInboxDuplicateWasRecorded() => _skipReason.ShouldBe("inbox_duplicate");

        public void AndEachDeliveryWasProbedOnce()
        {
            _inbox.Lookups.ShouldBe(2);
            _inbox.Reservations.ShouldBe(1);
        }

        public void ThenTheDuplicateWasSkipped(string id)
        {
            _duplicate.ShouldBeTrue();
            _independent.Calls.ShouldBe(new[] { id });
        }

        public async Task AndFreshWorkHasNoOrdinaryReceipt(string id)
        {
            await using var updated = Build(ordinary: false);
            var fresh = id + "-new";
            (await DeliverAsync(updated, fresh)).ShouldBeTrue();
            (await DeliverAsync(updated, fresh)).ShouldBeTrue();
            _independent.Calls.ShouldBe(new[] { id, fresh, fresh });
        }

        public async Task WhenBothPayloadsAreUnreadable(string id, bool ordinary)
        {
            await using var updated = Build(ordinary);
            _duplicate = await DeliverAsync(updated, id, unreadable: true);
            _fresh = await DeliverAsync(updated, id + "-new", unreadable: true);
        }

        public async Task WhenAReplicaCommitsDuringDecoding(string id)
        {
            await using var provider = Build(ordinary: true);
            _duplicate = await DeliverAsync(provider, id, reader: new RacingReader(() => GivenAnOrdinaryCommit(id)));
        }

        public void ThenOnlyTheDuplicateWasAccepted(string id)
        {
            ThenTheDuplicateWasSkipped(id);
            _fresh.ShouldBeFalse();
        }

        public async Task WhenNoSubscribersRemain(string id)
        {
            await using var provider = Build(ordinary: false, removeAll: true);
            _duplicate = await DeliverAsync(provider, id, unreadable: true);
            _fresh = await DeliverAsync(provider, id + "-new", unreadable: true);
            (await DeliverAsync(provider, id + "-readable")).ShouldBeTrue();
            if (!outbox) _inbox.Reservations.ShouldBe(1);
        }

        public async Task WhenTheReceiptLookupCancelsTheDelivery(string id)
        {
            using var stop = new CancellationTokenSource();
            _inbox.AfterLookup = stop.Cancel;
            await using var provider = Build(ordinary: true);
            _failure = await Record.ExceptionAsync(() => DeliverAsync(provider, id, token: stop.Token));
        }

        public void ThenCancellationWins(string id)
        {
            _failure.ShouldBeOfType<OperationCanceledException>();
            _independent.Calls.ShouldBe(new[] { id });
            _inbox.Reservations.ShouldBe(1);
        }

        private ServiceProvider Build(bool ordinary, bool removeAll = false)
        {
            var services = new ServiceCollection();
            services.AddMetrics();
            if (factory)
            {
                services.AddTransient<ICommandHandler<Start>>(_ => ordinary ? this : _independent);
            }
            else
            {
                services.AddSingleton<ICommandHandler<Start>>(ordinary ? this : _independent);
            }
            if (!removeAll) services.AddSingleton<IEventHandler<Notice>>(_independent);
            if (ordinary)
            {
                services.AddSingleton<IEventHandler<Notice>>(this);
            }

            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:consumer");
                routes.UseDirect(direct =>
                {
                    direct.Send<Start>();
                    direct.Publish<Notice>();
                });
                if (outbox)
                {
                    routes.UseOutbox(o => o.UseStore(_outbox));
                }
                else
                {
                    routes.UseInbox(o => o.UseStore(_inbox));
                }
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private async Task<bool> DeliverAsync(IServiceProvider provider, string id, bool unreadable = false,
            IMessageSerializer? reader = null, CancellationToken token = default)
        {
            if (broker)
            {
                var contracts = new Dictionary<string, Type> { ["input"] = command ? typeof(Start) : typeof(Notice) };
                var receiver = new ReceivedMessageProcessor(contracts, reader ?? new SystemTextJsonMessageSerializer(),
                    provider.GetRequiredService<HandlerRunner>());
                var envelope = new MessageEnvelope(id, "urn:sender", "input", DateTimeOffset.UtcNow,
                    "application/json", "conversation", null, unreadable ? "{"u8.ToArray() : "{}"u8.ToArray());
                return (await receiver.ProcessAsync(envelope, token)).IsHandled;
            }

            using var sending = MessageScope.BeginSendingAs(new MessageMetadata(id, "conversation", null));
            var router = provider.GetRequiredService<IRoute66Router>();
            if (command)
            {
                await router.SendAsync(new Start());
            }
            else
            {
                await router.PublishAsync(new Notice());
            }
            return true;
        }
    }
}
