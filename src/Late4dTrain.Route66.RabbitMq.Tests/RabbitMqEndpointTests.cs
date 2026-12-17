using System.Reflection;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqEndpointTests
{
    [Theory]
    [AutoData]
    public async Task TwoQueuesIsolateHandlersAndRetryOnlyTheFailedSubscriber(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenTwoSubscribersOnTheSameContract())
            .When(_ => fixture.WhenBothReceiveTheSameEvent())
            .Then(_ => fixture.ThenOnlyTheBoardWaitsForRecovery())
            .And(_ => fixture.AndOnlyTheBoardRetries())
            .BDDfy();
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("same queue")]
    [InlineData("same endpoint")]
    [InlineData("changed id")]
    [InlineData("unbound")]
    [InlineData("command")]
    [InlineData("query")]
    public void ALogicalSubscriberUsesOneStableEventReceiver(string invalid)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:consumer");
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
            {
                mq.Receive<Notice>().Endpoint("board").From("board");
                switch (invalid)
                {
                    case "mixed": mq.Receive<Notice>().From("board"); break;
                    case "same queue": mq.Receive<Notice>().Endpoint("mail").From("board"); break;
                    case "same endpoint": mq.Receive<Notice>().Endpoint("board").From("mail"); break;
                    case "changed id": mq.Receive<Notice>().Endpoint("mail").DurableRetry("other").From("mail"); break;
                    case "unbound": mq.Receive<Notice>().Endpoint("mail"); break;
                    case "command": mq.Receive<Submit>().Endpoint("mail").From("mail"); break;
                    case "query": mq.Receive<Lookup>().Endpoint("mail").From("mail"); break;
                }
            });
        }));
    }

    [Theory]
    [AutoData]
    public async Task AConfiguredNamedEndpointCannotUseAnUnkeyedHandler(Guid id)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionString"] = RabbitMqReceiveFixture.ReceiverSettings,
            ["Receive:0:MessageType"] = "notice.rabbit.v2",
            ["Receive:0:Queue"] = id.ToString(),
            ["Receive:0:Endpoint"] = "board",
            ["Receive:0:RequireHandler"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Notice>>(new Subscriber());
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:configured");
            routes.UseRabbitMq(config);
        });
        await using var provider = services.BuildServiceProvider();
        var loop = provider.GetRequiredService<RabbitMqReceiveLoop>();
        Assert.Throws<Receiving.RequiredHandlerUnavailableException>(loop.ValidateHandlers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrokerHeadersPreserveOnlySuppliedOccurrenceAndCannotChooseASubscriber(bool known)
    {
        DateTimeOffset? time = known ? DateTimeOffset.UnixEpoch.AddDays(10) : null;
        using var metadata = MessageScope.BeginEvent(new EventMetadata(time, "orders", "urn:schema",
            new Dictionary<string, string> { ["region"] = "uk" }, "order-42", 5));
        var envelope = await new MessageEnvelopeFactory(new Uri("urn:sender"))
            .CreateAsync(new Notice(Guid.NewGuid()), new SystemTextJsonMessageSerializer());
        var properties = RabbitMqMessageFactory.CreateProperties(envelope, DateTimeOffset.UtcNow.AddDays(2));
        var headers = properties.Headers.ShouldNotBeNull();
        headers.ContainsKey("cloudEvents_time").ShouldBe(known);
        foreach (var key in headers.Keys.ToArray())
        {
            if (headers[key] is string value) headers[key] = System.Text.Encoding.UTF8.GetBytes(value);
        }
        var parsed = RabbitMqMessageReader.TryRead(properties, envelope.Data, out _).ShouldNotBeNull();
        parsed.Event.OccurredAt.ShouldBe(time);
        parsed.Event.Subject.ShouldBe("orders");
        parsed.Event.Schema.ShouldBe("urn:schema");
        parsed.Event.Extensions["region"].ShouldBe("uk");
        parsed.Event.StreamKey.ShouldBe("order-42");
        parsed.Event.Sequence.ShouldBe(5);

        headers["cloudEvents_endpoint"] = "mail";
        RabbitMqMessageReader.TryRead(properties, envelope.Data, out _).ShouldBeNull();
    }

    [MessageType("notice.rabbit.v2")]
    public sealed record Notice(Guid Id) : IEvent;
    public sealed record Submit : ICommand;
    public sealed record Lookup : IQuery<string>;

    private sealed class Subscriber : IEventHandler<Notice>
    {
        public List<string> Seen { get; } = new();
        public bool Available { get; set; } = true;

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Seen.Add(context.MessageId);
            return Available ? Task.CompletedTask : throw new IOException("Projection unavailable.");
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly Subscriber _board = new() { Available = false };
        private readonly Subscriber _mail = new();
        private readonly Clock _clock = new();
        private ServiceProvider _provider = null!;
        private RecoveryDispatcher Worker => _provider.GetRequiredService<RecoveryDispatcher>();
        private string _messageId = null!;

        public void GivenTwoSubscribersOnTheSameContract()
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:consumer");
                routes.UseRecovery(options =>
                {
                    options.UseInMemoryStoreForTests();
                    options.Policy.InitialDelay = TimeSpan.FromSeconds(1);
                    options.Policy.JitterRatio = 0;
                });
                routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                    mq.Receive<Notice>().WithHandler(_ => _board).Endpoint("board")
                        .RequireHandler().DurableRetry("board").From("board"));
            });
            services.AddRoute66(routes => routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                mq.Receive<Notice>().Endpoint("mail").WithHandler(_ => _mail).RequireHandler().From("mail")));
            _provider = services.BuildServiceProvider(validateScopes: true);
            _provider.GetServices<IEventHandler<Notice>>().ShouldBeEmpty();
        }

        public async Task WhenBothReceiveTheSameEvent()
        {
            var envelope = await new MessageEnvelopeFactory(new Uri("urn:sender"))
                .CreateAsync(new Notice(id), new SystemTextJsonMessageSerializer());
            _messageId = envelope.Id;
            foreach (var loop in _provider.GetServices<RabbitMqReceiveLoop>())
            {
                loop.ValidateHandlers();
                var channel = DispatchProxy.Create<IChannel, RabbitMqReceiveFixture.SettlementChannel>();
                var delivery = new BasicDeliverEventArgs("consumer", 1, false, "events", "ready",
                    RabbitMqMessageFactory.CreateProperties(envelope), envelope.Data, CancellationToken.None);
                await loop.HandleAsync(channel, delivery);
                ((RabbitMqReceiveFixture.SettlementChannel)channel).Acknowledgements.ShouldHaveSingleItem();
            }
        }

        public async Task ThenOnlyTheBoardWaitsForRecovery()
        {
            _board.Seen.ShouldHaveSingleItem().ShouldBe(_messageId);
            _mail.Seen.ShouldHaveSingleItem().ShouldBe(_messageId);
            (await Worker.ListAsync()).ShouldHaveSingleItem().EndpointId.ShouldBe("board");
        }

        public async Task AndOnlyTheBoardRetries()
        {
            _clock.Now = _clock.Now.AddSeconds(1);
            _board.Available = true;
            (await Worker.DrainAsync()).ShouldBe(1);
            _board.Seen.ShouldBe(new[] { _messageId, _messageId });
            _mail.Seen.ShouldHaveSingleItem().ShouldBe(_messageId);
            (await Worker.ListAsync()).ShouldHaveSingleItem().Status.ShouldBe(RecoveryStatus.Completed);
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
