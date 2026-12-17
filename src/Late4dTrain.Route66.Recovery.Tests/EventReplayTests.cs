using System.Diagnostics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests;

namespace Late4dTrain.Route66.Recovery.Tests;

public sealed class EventReplayTests
{
    [Theory]
    [AutoData]
    public async Task AFilterChangeDuringAnOutageCannotRetireUnprocessedWork(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAnUnavailableBoard())
            .When(_ => scenario.WhenTheEndpointFilterChanges())
            .Then(_ => scenario.ThenTheOriginalDeliveryRemainsRecoverable())
            .And(_ => scenario.AndRestoringTheFilterResumesOneEventWithItsOriginalMetadata())
            .BDDfy();
    }

    private sealed class Scenario(Guid id) : IEventHandler<Order>, IAsyncDisposable
    {
        private readonly Clock _clock = new();
        private readonly InMemoryRecoveryStore _store = new();
        private readonly ActivityTraceId _trace = ActivityTraceId.CreateRandom();
        private ServiceProvider _host = null!;
        private int _calls;
        private MessageMetadata? _seen;
        private RecoverySummary _parked = null!;
        private RecoveryDispatcher Worker => _host.GetRequiredService<RecoveryDispatcher>();
        private BrokerEndpoint Endpoint => _host.GetRequiredService<BrokerEndpoint>();

        private ServiceProvider Host(string subject)
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddKeyedSingleton<IEventHandler<Order>>("board", this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:board");
                routes.RegisterEndpoint("board", [typeof(Order)]);
                routes.EventContract<Order>("board", c =>
                {
                    c.Alias("v1");
                    c.Schema("urn:schema");
                    c.Subject(subject);
                    c.Extension("tenant");
                });
                routes.UseRecovery(options =>
                {
                    options.UseInMemoryStoreForTests(_store);
                    options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
                    options.Policy.JitterRatio = 0;
                });
            });
            services.AddSingleton(sp => new BrokerEndpoint("board", "queue", new ReceivedMessageProcessor(
                sp.GetMessageTypesByName([typeof(Order)]), new SystemTextJsonMessageSerializer(),
                sp.GetRequiredService<HandlerRunner>(), null, null, null, null, [typeof(Order)], sp.GetEventEndpoint("board"))));
            return services.BuildServiceProvider(validateScopes: true);
        }

        private MessageEnvelope InputEvent(long version) =>
            new(id.ToString(), "urn:kitchen", "v1", DateTimeOffset.UnixEpoch, "application/json", "c", "cause",
                Input().Data, $"00-{_trace}-0123456789abcdef-01")
            {
                Event = new EventMetadata(DateTimeOffset.UnixEpoch, "orders", "urn:schema",
                    new Dictionary<string, string> { ["tenant"] = "one", ["optional"] = "discard" }, "stream", version)
            };

        public async Task GivenAnUnavailableBoard()
        {
            _host = Host("orders");
            (await Worker.ProcessAsync(Endpoint, InputEvent(7))).IsHandled.ShouldBeTrue();
            var unsupported = new MessageEnvelope(id.ToString(), "urn:kitchen", "v1", DateTimeOffset.UnixEpoch,
                "text/xml", "c", "cause", Input().Data)
            { Event = InputEvent(7).Event };
            (await Worker.ProcessAsync(Endpoint, unsupported)).IsHandled.ShouldBeFalse();
            var item = (await Worker.ListAsync()).Single();
            var saved = await _store.FindAsync(DeliveryIdentity.ConsumerKey("urn:board"), item.Key, default);
            saved.ShouldNotBeNull().Document.ShouldNotContain("discard");
            item.Status.ShouldBe(RecoveryStatus.Pending);
        }

        public async Task WhenTheEndpointFilterChanges()
        {
            await _host.DisposeAsync();
            _host = Host("different");
            _clock.Advance(1);
            (await Worker.DrainAsync()).ShouldBe(1);
        }

        public async Task ThenTheOriginalDeliveryRemainsRecoverable()
        {
            _calls.ShouldBe(1);
            _parked = (await Worker.ListAsync()).ShouldHaveSingleItem();
            _parked.Status.ShouldBe(RecoveryStatus.Quarantined);
            _parked.ErrorCode.ShouldBe("filter_changed");
        }

        public async Task AndRestoringTheFilterResumesOneEventWithItsOriginalMetadata()
        {
            await _host.DisposeAsync();
            _host = Host("orders");
            var linked = false;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == Route66Telemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "replay" && activity.Links.Any(l => l.Context.TraceId == _trace)) linked = true;
                }
            };
            ActivitySource.AddActivityListener(listener);
            await Worker.ResumeAsync(_parked.Key, _parked.Revision, "repair", "Restored filter");
            (await Worker.DrainAsync()).ShouldBe(1);
            (await Worker.ProcessAsync(Endpoint, InputEvent(7))).IsHandled.ShouldBeTrue();
            (await Worker.ProcessAsync(Endpoint, InputEvent(8))).IsHandled.ShouldBeTrue();
            var records = await Worker.ListAsync();
            records.Single(x => x.Status == RecoveryStatus.Completed).BlockedReason.ShouldBeNull();
            records.Single(x => x.Status == RecoveryStatus.Quarantined).BlockedReason.ShouldBe("identity_conflict");
            linked.ShouldBeTrue();
            _calls.ShouldBe(2);
            _seen.ShouldNotBeNull().MessageId.ShouldBe(id.ToString());
            _seen.WireType.ShouldBe("v1");
            _seen.Event.OccurredAt.ShouldBe(DateTimeOffset.UnixEpoch);
            _seen.Event.Extensions.Single().Value.ShouldBe("one");
            _seen.Event.Sequence.ShouldBe(7);
        }

        public Task HandleAsync(IMessageContext<Order> context, CancellationToken token)
        {
            if (++_calls == 1) throw new IOException();
            _seen = ((IMessageMetadataContext)context).Metadata;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _host?.DisposeAsync() ?? default;
    }
}
