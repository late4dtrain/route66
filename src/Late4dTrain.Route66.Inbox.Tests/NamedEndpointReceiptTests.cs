using System.Collections.Concurrent;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Inbox.Tests;

public class NamedEndpointReceiptTests
{
    private const string Board = "order-board";
    private const string Notifications = "notifications";
    private const string Consumer = "urn:shop";
    private const string Producer = "urn:kitchen";

    public enum Selection { Inbox, Outbox, Split }

    [Theory]
    [InlineAutoData(Selection.Inbox)]
    [InlineAutoData(Selection.Outbox)]
    [InlineAutoData(Selection.Split)]
    public void ParallelCopiesShareOneReceiptPerEndpointAcrossProviderRestarts(Selection selection, Scenario scenario)
    {
        this.Given(_ => scenario.GivenTwoNamedSubscriptions(selection))
            .When(_ => scenario.WhenEachCopyArrivesAtTwoReplicas())
            .Then(_ => scenario.ThenEachEndpointHasItsOwnEffectAndReceipt())
            .And(_ => scenario.AndACacheHitAndAColdReplayCannotRepeatEitherEffect())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void APhaseThreeRetryHonoursOnlyAnExplicitlyReconciledReceipt(bool reconciled, Scenario scenario)
    {
        this.Given(_ => scenario.GivenAPendingRetryFromBeforeTheCutover(reconciled))
            .When(_ => scenario.WhenTheNewWorkerRunsAndTheSecondSubscriberReceivesItsCopy())
            .Then(_ => scenario.ThenOnlyReconciledWorkWasSkipped(reconciled))
            .BDDfy();
    }

    [Theory]
    [InlineData("all")]
    [InlineData("event")]
    [InlineData("endpoint")]
    public void OverlappingTransactionOwnersFailAcrossRegistrations(string scope)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(Consumer);
            routes.RegisterEndpoint(Board, [typeof(Placed)]);
            routes.UseInbox(options =>
            {
                options.UseInMemoryStore();
                if (scope == "event") options.For<Placed>();
                if (scope == "endpoint") options.ForEndpoint(Board);
            });
        });
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                options.For<Placed>(Board);
            })));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProducerOnlyStoreCannotClaimANamedHandlerGroup(bool selectAll)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.Source = new Uri(Consumer);
            routes.RegisterEndpoint(Board, [typeof(Placed)]);
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                options.ProducerOnly = true;
                if (selectAll) options.ForEndpoint(Board);
                else options.For<Placed>(Board);
            });
        }));
    }

    [MessageType("placed.v2")]
    public sealed record Placed(int OrderId) : IEvent;
    public sealed record Recorded(string Subscriber) : IEvent;

    public sealed class Scenario : TimeProvider, IHandledMessageStore, IEventHandler<Recorded>
    {
        private readonly InMemoryInboxStore _inbox = new();
        private readonly InMemoryOutboxStore _outbox = new();
        private readonly InMemoryRecoveryStore _recovery = new();
        private readonly ConcurrentDictionary<string, bool> _cache = new();
        private readonly ConcurrentBag<string> _invocations = new();
        private readonly ConcurrentBag<(string Endpoint, MessageMetadata Metadata)> _children = new();
        private readonly string _owner = DeliveryIdentity.ConsumerKey(Consumer);
        private Selection _selection;

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

        public void GivenTwoNamedSubscriptions(Selection selection) => _selection = selection;

        private ServiceProvider Build(bool cache = true)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton<IEventHandler<Recorded>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri(Consumer);
                routes.UseDirect(direct => direct.Publish<Recorded>());
                routes.UseRecovery(options => options.UseInMemoryStoreForTests(_recovery));
                foreach (var name in new[] { Board, Notifications })
                {
                    routes.RegisterEndpoint(name, [typeof(Placed)]);
                    routes.EventContract<Placed>(name, contract =>
                    {
                        contract.Extension("tenant", propagate: true);
                        contract.Extension("private");
                        contract.Convert("placed.v1", bytes =>
                        {
                            using var json = JsonDocument.Parse(bytes);
                            return JsonSerializer.SerializeToUtf8Bytes(new Placed(json.RootElement.GetProperty("Number").GetInt32()));
                        });
                    });
                    services.AddKeyedScoped<IEventHandler<Placed>>(name, (_, _) => new Subscriber(name, this));
                    services.AddSingleton(sp => new BrokerEndpoint(name, "queue-" + name, new ReceivedMessageProcessor(
                        new Dictionary<string, Type> { ["placed.v2"] = typeof(Placed) }, new SystemTextJsonMessageSerializer(),
                        sp.GetRequiredService<HandlerRunner>(), cache ? this : null, null, null, null, [typeof(Placed)],
                        sp.GetEventEndpoint(name))));
                }
                if (_selection != Selection.Outbox)
                {
                    routes.UseInbox(options =>
                    {
                        options.UseStore(_inbox);
                        options.ForEndpoint(Board);
                        if (_selection == Selection.Inbox) options.For<Placed>(Notifications);
                    });
                }
                if (_selection != Selection.Inbox)
                {
                    routes.UseOutbox(options =>
                    {
                        options.UseStore(_outbox);
                        options.For<Placed>(Notifications);
                        if (_selection == Selection.Outbox) options.ForEndpoint(Board);
                    });
                }
            });
            return services.BuildServiceProvider(validateScopes: true);
        }

        private static MessageEnvelope Envelope() =>
            new("42", Producer, "placed.v2", DateTimeOffset.UnixEpoch, "application/json", "conversation", "request",
                JsonSerializer.SerializeToUtf8Bytes(new Placed(42)))
            {
                Event = new EventMetadata(DateTimeOffset.UnixEpoch, extensions: new Dictionary<string, string>
                {
                    ["tenant"] = "shop",
                    ["private"] = "local"
                })
            };

        private sealed class Subscriber(string endpoint, Scenario fixture) : IEventHandler<Placed>
        {
            public async Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
            {
                await Task.Yield();
                var metadata = ((IMessageMetadataContext)context).Metadata;
                metadata.Endpoint.ShouldBe(endpoint);
                metadata.Source.ShouldBe(Producer);
                context.MessageId.ShouldBe("42");
                context.Message.OrderId.ShouldBe(42);
                fixture._invocations.Add(endpoint);
                await context.PublishAsync(new Recorded(endpoint), token);
            }
        }

        public Task HandleAsync(IMessageContext<Recorded> context, CancellationToken token)
        {
            _children.Add((context.Message.Subscriber, ((IMessageMetadataContext)context).Metadata));
            return Task.CompletedTask;
        }

        public Task<bool> WasHandledAsync(string id, CancellationToken token) => Task.FromResult(_cache.ContainsKey(id));

        public Task RememberAsync(string id, CancellationToken token)
        {
            _cache[id] = true;
            return Task.CompletedTask;
        }

        public async Task WhenEachCopyArrivesAtTwoReplicas()
        {
            await using var first = Build();
            await using var second = Build();
            var deliveries = new[] { first, second }.SelectMany(p => p.GetServices<BrokerEndpoint>())
                .Select(endpoint => endpoint.Processor.ProcessAsync(Envelope()));
            (await Task.WhenAll(deliveries)).ShouldAllBe(x => x.IsHandled);
        }

        public async Task ThenEachEndpointHasItsOwnEffectAndReceipt()
        {
            _invocations.OrderBy(x => x, StringComparer.Ordinal).ShouldBe(new[] { Notifications, Board });
            _children.Select(x => x.Endpoint).OrderBy(x => x, StringComparer.Ordinal).ShouldBe(new[] { Notifications, Board });
            foreach (var (name, metadata) in _children)
            {
                metadata.CausationId.ShouldBe("42");
                metadata.CorrelationId.ShouldBe("conversation");
                metadata.MessageId.ShouldNotBe("42");
                metadata.Event.Extensions.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, string>("tenant", "shop"));
                var identity = DeliveryIdentity.ForBroker(Producer, "42", name);
                var inbox = _selection == Selection.Inbox || _selection == Selection.Split && name == Board;
                (await _inbox.IsCommittedAsync(_owner, identity.StorageKey, default)).ShouldBe(inbox);
                (await _outbox.IsCommittedAsync(_owner, identity.StorageKey, default)).ShouldBe(!inbox);
                _cache.ContainsKey(identity.HandledKey).ShouldBe(!inbox);
            }
            _children.Select(x => x.Metadata.MessageId).Distinct().Count().ShouldBe(2);
        }

        public async Task AndACacheHitAndAColdReplayCannotRepeatEitherEffect()
        {
            foreach (var cache in new[] { true, false })
            {
                await using var provider = Build(cache);
                foreach (var endpoint in provider.GetServices<BrokerEndpoint>())
                    (await endpoint.Processor.ReplayAsync(Envelope())).IsHandled.ShouldBeTrue();
            }
            await ThenEachEndpointHasItsOwnEffectAndReceipt();
        }

        public async Task GivenAPendingRetryFromBeforeTheCutover(bool reconciled)
        {
            GivenTwoNamedSubscriptions(Selection.Inbox);
            using var input = new StreamReader(typeof(Scenario).Assembly.GetManifestResourceStream("Phase3Delivery.json")!);
            var key = DeliveryIdentity.ConsumerKey(JsonSerializer.Serialize(new[] { "delivery:v1", Consumer, Board, Producer, "42" }));
            var row = new RecoveryRow(_owner, key, Guid.NewGuid().ToString("N"), RecoveryStatus.Pending,
                GetUtcNow().UtcTicks, await input.ReadToEndAsync());
            (await _recovery.TryWriteAsync(row, null, null, default)).ShouldBeTrue();

            // The old global receipt cannot prove which new endpoint already applied its effect.
            await CommitAsync(DeliveryIdentity.ForBroker(Producer, "42"));
            if (reconciled) await CommitAsync(DeliveryIdentity.ForBroker(Producer, "42", Board));
        }

        private async Task CommitAsync(DeliveryIdentity identity)
        {
            await using var transaction = (await _inbox.BeginAsync(_owner, identity.StorageKey, default)).ShouldNotBeNull();
            await transaction.CommitAsync(default);
        }

        public async Task WhenTheNewWorkerRunsAndTheSecondSubscriberReceivesItsCopy()
        {
            await using var provider = Build();
            var worker = provider.GetRequiredService<RecoveryDispatcher>();
            (await worker.DrainAsync()).ShouldBe(1);
            (await worker.ListAsync()).ShouldHaveSingleItem().Status.ShouldBe(RecoveryStatus.Completed);
            var notifications = provider.GetServices<BrokerEndpoint>().Single(x => x.Id == Notifications);
            (await worker.ProcessAsync(notifications, Envelope())).IsHandled.ShouldBeTrue();
        }

        public void ThenOnlyReconciledWorkWasSkipped(bool reconciled)
        {
            _invocations.Count(x => x == Board).ShouldBe(reconciled ? 0 : 1);
            _invocations.Count(x => x == Notifications).ShouldBe(1);
        }
    }
}
