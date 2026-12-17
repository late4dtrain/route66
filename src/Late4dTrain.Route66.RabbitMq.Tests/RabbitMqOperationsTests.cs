using System.Reflection;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;
using TestStack.BDDfy;
using Proxy = Late4dTrain.Route66.RabbitMq.Tests.RabbitMqChannelLifecycleTests.Proxy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqOperationsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClosedConnectionIsReplacedOnlyWhenTheSdkCannotRecoverIt(bool automaticRecovery)
    {
        var opened = 0;
        var discarded = 0;
        var validated = 0;
        var disconnected = false;
        var channel = Proxy.For<IChannel>((method, _) => throw new InvalidOperationException(method));
        var factory = Proxy.For<IConnectionFactory>((method, _) =>
        {
            method.ShouldBe(nameof(IConnectionFactory.CreateConnectionAsync));
            var first = ++opened == 1;
            return Task.FromResult(Proxy.For<IConnection>((call, _) =>
            {
                var closed = first && disconnected;
                switch (call)
                {
                    case "get_IsOpen": return !closed;
                    case nameof(IConnection.CreateChannelAsync):
                        return closed ? throw new IOException("Disconnected") : Task.FromResult(channel);
                    case nameof(IConnection.CloseAsync): return Task.CompletedTask;
                    case nameof(IAsyncDisposable.DisposeAsync):
                        discarded++;
                        return ValueTask.CompletedTask;
                    default: throw new InvalidOperationException(call);
                }
            }));
        });

        await using var connection = new RabbitMqConnection(factory, () => validated++, automaticRecovery);
        Task<IChannel> Open() => connection.CreateChannelAsync(new CreateChannelOptions(false, false));
        (await Open()).ShouldBeSameAs(channel);
        disconnected = true;
        if (automaticRecovery)
        {
            await Assert.ThrowsAsync<IOException>(Open);
            disconnected = false;
        }
        (await Open()).ShouldBeSameAs(channel);
        (await Open()).ShouldBeSameAs(channel);
        opened.ShouldBe(automaticRecovery ? 1 : 2);
        validated.ShouldBe(opened);
        discarded.ShouldBe(automaticRecovery ? 0 : 1);
    }

    [Theory]
    [AutoData]
    public async Task RedeliveryAfterAnAmbiguousAcknowledgementCommitsOneEffect(Guid id)
    {
        await using var fixture = new Delivery(id);
        this.Given(_ => fixture.GivenAReceiverWithItsOwnFactory())
            .When(_ => fixture.WhenAcknowledgementFailsAfterCommit())
            .Then(_ => fixture.ThenTheProbeTracksTheCallbackThroughSettlement())
            .And(_ => fixture.AndRedeliveryOnlyAcknowledgesTheCommittedMessage())
            .BDDfy();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomFactoryCachesAreScopedToRegistrationProviderAndDirection(bool separateFactories)
    {
        await using var first = new RabbitMqConnectionCache();
        await using var second = new RabbitMqConnectionCache();
        var options = new Route66RabbitMqOptions { Factory = new ConnectionFactory() };
        var a = options.Snapshot();
        if (separateFactories) options.Factory = new ConnectionFactory();
        var b = options.Snapshot();
        var sending = first.GetConnection(a);
        first.GetConnection(a).ShouldBeSameAs(sending);
        first.GetReceivingConnection(a).ShouldNotBeSameAs(sending);
        first.GetConnection(b).ShouldNotBeSameAs(sending);
        second.GetConnection(a).ShouldNotBeSameAs(sending);
        first.GetQueryChannel(a, null, Route66Metrics.Shared).ShouldNotBeSameAs(
            first.GetQueryChannel(b, null, Route66Metrics.Shared));
        var plain = new Route66RabbitMqOptions { ConnectionString = RabbitMqReceiveFixture.ReceiverSettings };
        first.GetConnection(plain.Snapshot()).ShouldBeSameAs(first.GetConnection(plain.Snapshot()));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("ambiguous")]
    [InlineData("mutated")]
    [InlineData("missing")]
    public async Task AFactoryCannotChangeThePhysicalSubscriptionAfterRegistration(string mode)
    {
        var services = new ServiceCollection();
        var factory = new ConnectionFactory { Uri = new Uri(RabbitMqReceiveFixture.ReceiverSettings) };
        void Register() => services.AddRoute66(routes =>
        {
            routes.UseRabbitMq(mode == "missing" ? null! : factory, mq =>
            {
                mq.Receive<Notice>().From("events");
                if (mode == "ambiguous") mq.ConnectionString = RabbitMqReceiveFixture.ReceiverSettings;
            });
            if (mode == "duplicate")
                routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq => mq.Receive<Notice>().From("events"));
        });
        if (mode == "missing")
        {
            Assert.Throws<ArgumentNullException>(Register);
            return;
        }
        if (mode != "mutated")
        {
            Assert.Throws<InvalidOperationException>(Register);
            return;
        }
        Register();
        await using var provider = services.BuildServiceProvider();
        factory.VirtualHost = "other";
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RabbitMqReceiveLoop>());
        error.Message.ShouldNotContain("other");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnencodableReplyFieldsCannotAliasAValidAddress(bool direct)
    {
        var address = (direct ? RabbitMqQueryChannel.DirectReplyTo + "." : "") + "answer\ud800";
        var policy = direct ? RabbitMqQueryReplies.Allow(directReplyTo: true) : RabbitMqQueryReplies.Allow([address]);
        policy.Allows(address, null).ShouldBeFalse();
    }

    [Theory]
    [InlineData("amq.rabbitmq.reply-to.token", true)]
    [InlineData("amq.rabbitmq.reply-to.", false)]
    [InlineData("amq.rabbitmq.reply-to", false)]
    [InlineData("amq.rabbitmq.reply-to-malformed", false)]
    [InlineData("amq.rabbitmq.reply-to.bad\r\n", false)]
    [InlineData("answers", true)]
    [InlineData("Answers", false)]
    [InlineData("other", false)]
    [InlineData(null, false)]
    public async Task TheReceiverRejectsUnknownDestinationsWithoutCallingTheHandler(string? destination, bool allow)
    {
        var handler = new LookupHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IQueryHandler<Lookup, string>>(handler);
        services.AddRoute66(routes => routes.UseRabbitMq(new ConnectionFactory(), mq =>
        {
            mq.Replies = RabbitMqQueryReplies.Allow(["answers"], directReplyTo: true);
            mq.Receive<Lookup>().From("queries");
        }));
        await using var provider = services.BuildServiceProvider();
        var loop = provider.GetRequiredService<RabbitMqReceiveLoop>();
        var channel = DispatchProxy.Create<IChannel, RabbitMqReceiveFixture.SettlementChannel>();
        var envelope = await new MessageEnvelopeFactory(new Uri("urn:customer"))
            .CreateAsync(new Lookup(), new SystemTextJsonMessageSerializer());
        var properties = RabbitMqMessageFactory.CreateQueryProperties(envelope, TimeSpan.FromSeconds(10));
        properties.ReplyTo = destination;
        if (allow)
        {
            // Keep this path offline. The predicate is also used on an actual Direct Reply-to in the broker tests.
            RabbitMqQueryReplies.Allow(["answers"], directReplyTo: true).Allows(destination, null).ShouldBeTrue();
            return;
        }
        await loop.HandleAsync(channel, new BasicDeliverEventArgs("consumer", 42, false, "", "queries",
            properties, envelope.Data, CancellationToken.None));
        handler.Calls.ShouldBe(0);
        ((RabbitMqReceiveFixture.SettlementChannel)channel).Rejections.ShouldHaveSingleItem().ShouldBe((42UL, false));
    }

    private sealed record Lookup : IQuery<string>;
    private sealed record Notice(Guid Id) : IEvent;

    private sealed class LookupHandler : IQueryHandler<Lookup, string>
    {
        public int Calls { get; private set; }
        public Task<string> HandleAsync(IQueryContext<Lookup> context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("ok");
        }
    }

    public class Channel : DispatchProxy
    {
        public List<int> Active { get; } = new();
        public IReceiverProbe Probe { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IChannel.BasicAckAsync)) throw new InvalidOperationException();
            Active.Add(Probe.ActiveCallbacks);
            if (Active.Count == 1) throw new IOException("Lost the acknowledgement.");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Delivery(Guid id) : IAsyncDisposable
    {
        private readonly IChannel _channel = DispatchProxy.Create<IChannel, Channel>();
        private readonly List<Guid> _seen = new();
        private ServiceProvider _provider = null!;
        private RabbitMqReceiveLoop _loop = null!;
        private IReceiverProbe _probe = null!;
        private MetricCollector<long> _settlements = null!;
        private MessageEnvelope _envelope = null!;

        public void GivenAReceiverWithItsOwnFactory()
        {
            var services = new ServiceCollection();
            var factory = new ConnectionFactory { HostName = "test.invalid", ClientProvidedName = "custom", AutomaticRecoveryEnabled = false };
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:consumer");
                routes.UseRabbitMq(factory, mq =>
                    mq.Receive<Notice>().Endpoint("board").WithHandler(_ => new Handler(this)).From("physical"));
                routes.UseOutbox(options => { options.ForEndpoint("board"); options.UseInMemoryStore(); });
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            _probe = _provider.GetServices<IReceiverProbe>().ShouldHaveSingleItem();
            _probe.EndpointId.ShouldBe("board");
            _probe.Snapshot.Endpoint.ShouldBe("physical");
            _loop = _provider.GetRequiredService<RabbitMqReceiveLoop>();
            _probe.Snapshot.ShouldBeSameAs(_loop.Snapshot);
            factory.ClientProvidedName.ShouldBe("custom");
            factory.AutomaticRecoveryEnabled.ShouldBeFalse();
            ((Channel)_channel).Probe = _probe;
            _settlements = new MetricCollector<long>(_provider.GetRequiredService<Route66Metrics>().Meter, "route66.settlements");
        }

        public async Task WhenAcknowledgementFailsAfterCommit()
        {
            _envelope = await new MessageEnvelopeFactory(new Uri("urn:orders"))
                .CreateAsync(new Notice(id), new SystemTextJsonMessageSerializer());
            await Assert.ThrowsAsync<IOException>(() => DeliverAsync(false));
        }

        private Task DeliverAsync(bool redelivery) => _loop.HandleAsync(_channel,
            new BasicDeliverEventArgs("consumer", 42, redelivery, "orders", "notice",
                RabbitMqMessageFactory.CreateProperties(_envelope), _envelope.Data, CancellationToken.None));

        public void ThenTheProbeTracksTheCallbackThroughSettlement()
        {
            _seen.ShouldHaveSingleItem().ShouldBe(id);
            _probe.ActiveCallbacks.ShouldBe(0);
            ((Channel)_channel).Active.ShouldHaveSingleItem().ShouldBe(1);
            var tags = _settlements.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags;
            tags.ShouldContainKeyAndValue("route66.endpoint", "board");
            tags.ShouldContainKeyAndValue("route66.processing.result", "handled");
            tags.ShouldContainKeyAndValue("route66.settlement.outcome", "failed");
        }

        public async Task AndRedeliveryOnlyAcknowledgesTheCommittedMessage()
        {
            await DeliverAsync(true);
            _seen.ShouldHaveSingleItem().ShouldBe(id);
            _probe.ActiveCallbacks.ShouldBe(0);
            ((Channel)_channel).Active.ShouldBe(new[] { 1, 1 });
            _settlements.GetMeasurementSnapshot().Last().Tags.ShouldContainKeyAndValue("route66.settlement.outcome", "succeeded");
        }

        private sealed class Handler(Delivery owner) : IEventHandler<Notice>
        {
            public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
            {
                owner._probe.ActiveCallbacks.ShouldBe(1);
                owner._seen.Add(context.Message.Id);
                return Task.CompletedTask;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _settlements?.Dispose();
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
