using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusEndpointTests
{
    [Theory]
    [AutoData]
    public async Task AliasesSubjectsAndSessionsAreScopedToEachSubscription(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenASessionBoardAndOrdinaryNotifications())
            .When(_ => fixture.WhenProvisioningTwice())
            .Then(_ => fixture.ThenTheBoardSelectsBothVersionsForTheRequestedSubject())
            .And(_ => fixture.AndEachSubscriptionResolvesOnlyItsOwnHandlers())
            .BDDfy();
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("session mismatch")]
    [InlineData("same entity")]
    [InlineData("same endpoint")]
    [InlineData("changed id")]
    [InlineData("unbound")]
    [InlineData("command")]
    [InlineData("query")]
    [InlineData("session command")]
    [InlineData("session query")]
    [InlineData("named subscription path")]
    [InlineData("session subscription path")]
    [InlineData("missing session topic")]
    public void NamedAndSessionReceiversRejectAmbiguousRoutes(string invalid)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:consumer");
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
            {
                bus.Receive<Notice>().Endpoint("board").From("orders", "board");
                switch (invalid)
                {
                    case "mixed": bus.Receive<Notice>().From("ORDERS", "board"); break;
                    case "session mismatch": bus.Receive<Notice>().UseSessions().Endpoint("board").From("orders", "BOARD"); break;
                    case "same entity": bus.Receive<Notice>().Endpoint("mail").From("orders", "BOARD"); break;
                    case "same endpoint": bus.Receive<Notice>().Endpoint("board").From("mail"); break;
                    case "changed id": bus.Receive<Notice>().Endpoint("mail").DurableRetry("other").From("mail"); break;
                    case "unbound": bus.Receive<Notice>().Endpoint("mail"); break;
                    case "command": bus.Receive<Submit>().Endpoint("mail").From("mail"); break;
                    case "query": bus.Receive<Lookup>().Endpoint("mail").From("mail"); break;
                    case "session command": bus.Receive<Submit>().UseSessions().From("mail"); break;
                    case "session query": bus.Receive<Lookup>().UseSessions().From("mail"); break;
                    case "named subscription path": bus.Receive<Notice>().Endpoint("mail").From("orders/Subscriptions/mail"); break;
                    case "session subscription path": bus.Receive<Notice>().UseSessions().From("orders/subscriptions/mail"); break;
                    case "missing session topic": bus.Publish<Notice>().UseSessions().To(" "); break;
                }
            });
        }));
    }

    [Theory]
    [AutoData]
    public async Task ConfiguredEventSessionsAreProvisionedAndBoundToTheReceiver(Guid id)
    {
        var name = id.ToString();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionString"] = ServiceBusReceiveFixture.ReceiverSettings,
            ["Receive:0:MessageType"] = "notice.servicebus.v2",
            ["Receive:0:Queue"] = name,
            ["Receive:0:Endpoint"] = "board",
            ["Receive:0:UseSessions"] = "true",
            ["Publish:0:MessageType"] = "notice.servicebus.v2",
            ["Publish:0:Topic"] = "orders",
            ["Publish:0:UseSessions"] = "true"
        }).Build();
        var admin = new InMemoryServiceBusAdministrationClient();
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusAdministrationClientFactory>(new Factory(admin));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:configured");
            routes.AddMessageTypesFrom(typeof(Notice).Assembly);
            routes.UseAzureServiceBus(config).EnsureCreated();
        });
        await using var provider = services.BuildServiceProvider();
        await provider.EnsureServiceBusEntitiesCreatedAsync();
        admin.SessionQueues.ShouldHaveSingleItem().ShouldBe(name);
        provider.GetRequiredService<ServiceBusReceiveLoop>().UsesSessions.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionEventsCarryTheirStreamWhenPublishedOrScheduled(bool scheduled)
    {
        var sender = new RecordingServiceBusSender();
        var transport = new ServiceBusEventTransport(sender, new MessageEnvelopeFactory(new Uri("urn:producer")),
            new SystemTextJsonMessageSerializer(), null, null, useSessions: true);
        var message = new Notice(Guid.NewGuid());
        var occurred = DateTimeOffset.UnixEpoch.AddDays(30);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.PublishAsync(message));
        using (MessageScope.BeginEvent(new EventMetadata(occurred, "orders", "urn:schema",
            new Dictionary<string, string> { ["region"] = "uk" }, "order-42", 5)))
        {
            if (scheduled)
                await transport.SchedulePublishAsync(message, DateTimeOffset.UtcNow.AddHours(2));
            else
                await transport.PublishAsync(message);
        }

        var sent = scheduled ? sender.ScheduledMessages.Single().Message : sender.SentMessages.Single();
        sent.SessionId.ShouldBe("order-42");
        var parsed = ServiceBusMessageReader.TryRead(ServiceBusReceiveFixture.AsReceived(sent), out _).ShouldNotBeNull();
        parsed.Event.StreamKey.ShouldBe(sent.SessionId);
        parsed.Event.Sequence.ShouldBe(5);
        parsed.Event.Subject.ShouldBe("orders");
        parsed.Event.OccurredAt.ShouldBe(occurred);
        parsed.Event.Schema.ShouldBe("urn:schema");
        parsed.Event.Extensions["region"].ShouldBe("uk");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExistingSourcesMustMatchTheReceiversSessionSetting(bool subscription, bool useSessions)
    {
        var admin = new InMemoryServiceBusAdministrationClient();
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusAdministrationClientFactory>(new Factory(admin));
        services.AddRoute66(routes => routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
        {
            var receiver = bus.Receive<Notice>();
            if (useSessions) receiver.UseSessions();
            if (subscription)
            {
                admin.AddSubscription("orders", "board");
                if (!useSessions) admin.SessionSubscriptions.Add(("orders", "board"));
                receiver.From("orders", "board");
            }
            else
            {
                admin.Queues.Add("board");
                if (!useSessions) admin.SessionQueues.Add("board");
                receiver.From("board");
            }
        }).EnsureCreated());
        await using var provider = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.EnsureServiceBusEntitiesCreatedAsync());
        error.Message.ShouldContain(useSessions ? "requires sessions" : "UseSessions");
        admin.Created.ShouldBeEmpty();
    }

    [Theory]
    [AutoData]
    public async Task ProvisioningAnExistingTypeRuleAlsoAddsTheManifestSubjectRule(Guid id)
    {
        var name = id.ToString();
        var admin = new InMemoryServiceBusAdministrationClient();
        var broad = ServiceBusModelFactory.RuleProperties("all-orders", new CorrelationRuleFilter
        {
            ApplicationProperties = { ["cloudEvents_type"] = "notice.servicebus.v2" }
        }, null);
        admin.AddSubscription("orders", name, broad);
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusAdministrationClientFactory>(new Factory(admin));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:reader");
            routes.EventContract<Notice>("board", c => c.Subject("table"));
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings,
                bus => bus.Receive<Notice>().Endpoint("board").From("orders", name)).EnsureCreated();
        });
        await using var provider = services.BuildServiceProvider();
        await provider.EnsureServiceBusEntitiesCreatedAsync();
        await provider.EnsureServiceBusEntitiesCreatedAsync();
        var rules = admin.Subscriptions[("orders", name)];
        rules.ShouldContain(broad);
        rules.Single(rule => rule != broad).Filter.ShouldBeOfType<CorrelationRuleFilter>()
            .ApplicationProperties.ShouldContainKeyAndValue("cloudEvents_subject", "table");
        admin.Created.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEventProcessorCannotAcquireQueryAnswerSessions(bool declareEventFirst)
    {
        var services = new ServiceCollection();
        void Answers() => services.AddRoute66(routes => routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings,
            bus => bus.AnswerQueue = "Responses"));
        void Events() => services.AddRoute66(routes => routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings,
            bus => bus.Receive<Notice>().UseSessions().From("responses")));
        if (declareEventFirst)
        {
            Events();
            Assert.Throws<InvalidOperationException>(Answers);
        }
        else
        {
            Answers();
            Assert.Throws<InvalidOperationException>(Events);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SessionSubscriptionsRequireLocalPublishersToSendTheStreamKey(bool publisherFirst)
    {
        var services = new ServiceCollection();
        void Publish() => services.AddRoute66(routes => routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings,
            bus => bus.Publish<Notice>().To("Orders")));
        void Receive() => services.AddRoute66(routes => routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings,
            bus => bus.Receive<Notice>().UseSessions().From("orders", "board")));
        if (publisherFirst)
        {
            Publish();
            Assert.Throws<InvalidOperationException>(Receive);
        }
        else
        {
            Receive();
            Assert.Throws<InvalidOperationException>(Publish);
        }
    }

    [Theory]
    [InlineData("router")]
    [InlineData("receiver")]
    [InlineData("provision")]
    public async Task LateWireAliasesCannotAdmitASessionlessLocalPublisher(string operation)
    {
        var services = new ServiceCollection();
        var admin = new InMemoryServiceBusAdministrationClient();
        services.AddSingleton<ServiceBusAdministrationClientFactory>(new Factory(admin));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:reader");
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
            {
                bus.Publish<Earlier>().To("Orders");
                bus.Receive<Notice>().UseSessions().Endpoint("board").From("orders", "board");
            }).EnsureCreated();
        });
        await using var original = services.BuildServiceProvider();
        services.AddRoute66(routes => routes.EventContract<Notice>("board", c => c.Alias("notice.servicebus.v1")));
        await using var replacement = services.BuildServiceProvider();
        var error = operation switch
        {
            "router" => Assert.Throws<InvalidOperationException>(() => replacement.GetRequiredService<IRoute66Router>()),
            "receiver" => Assert.Throws<InvalidOperationException>(() => replacement.GetRequiredService<ServiceBusReceiveLoop>()),
            _ => await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.EnsureServiceBusEntitiesCreatedAsync())
        };
        error.Message.ShouldContain("UseSessions");
        admin.Created.ShouldBeEmpty();
        original.GetRequiredService<ServiceBusReceiveLoop>().UsesSessions.ShouldBeTrue();
        original.GetRequiredService<IRoute66Router>().ShouldNotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionProcessorRenewsTheLockAndSerialisesEachStream(bool subscription)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var clients = new ServiceBusClientCache(provider);
        var registration = new Route66AzureServiceBusOptions { ConnectionString = ServiceBusReceiveFixture.ReceiverSettings };
        await using var sessions = clients.CreateEventSessionProcessor(registration,
            "orders", subscription ? "board" : null, 4);
        sessions.ReceiveMode.ShouldBe(ServiceBusReceiveMode.PeekLock);
        sessions.AutoCompleteMessages.ShouldBeFalse();
        sessions.MaxConcurrentCallsPerSession.ShouldBe(1);
        sessions.MaxConcurrentSessions.ShouldBe(4);
        sessions.MaxAutoLockRenewalDuration.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Theory]
    [AutoData]
    public async Task SessionLifecyclePreservesPreflightAndCancellation(Guid id)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => { });
        await using var provider = services.BuildServiceProvider();
        await using var client = new ServiceBusClient(ServiceBusReceiveFixture.ReceiverSettings);
        var sessions = new UnstartedSessionProcessor(client, id.ToString());
        var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["ready"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(), null, null, null, null,
            new[] { typeof(Notice) }, new EventEndpoint("board"));
        await using var loop = new ServiceBusReceiveLoop(sessions, messages, null, null, NullLogger.Instance,
            Route66Metrics.Shared, TimeProvider.System);
        await Assert.ThrowsAsync<TaskCanceledException>(() => loop.StartAsync(new CancellationToken(true)));
        loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
        await Assert.ThrowsAsync<RequiredHandlerUnavailableException>(() => loop.StartAsync());
        loop.Snapshot.Cause.ShouldBe(ReceiverCause.InvalidHandler);
        sessions.StartCount.ShouldBe(0);
    }

    [Theory]
    [AutoData]
    public async Task StoppedSessionProcessorCannotAcknowledgeALateArrival(Guid id)
    {
        var services = new ServiceCollection();
        var subscriber = new Subscriber();
        services.AddSingleton<IEventHandler<Notice>>(subscriber);
        services.AddRoute66(routes => { });
        await using var provider = services.BuildServiceProvider();
        await using var client = new ServiceBusClient(ServiceBusReceiveFixture.ReceiverSettings);
        var sessions = new ManualSessionProcessor(client);
        var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice.servicebus.v2"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>());
        await using var loop = new ServiceBusReceiveLoop(sessions, messages, null, null, NullLogger.Instance,
            Route66Metrics.Shared, TimeProvider.System);
        using var metadata = MessageScope.BeginEvent(new EventMetadata(DateTimeOffset.UtcNow, streamKey: "order", sequence: 1));
        var envelope = await new MessageEnvelopeFactory(new Uri("urn:test")).CreateAsync(new Notice(id), new SystemTextJsonMessageSerializer());
        var sent = ServiceBusMessageFactory.Create(envelope);
        var incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(body: sent.Body, messageId: sent.MessageId,
            contentType: sent.ContentType, properties: sent.ApplicationProperties, sessionId: "order");
        var receiver = new SessionReceiver();
        await loop.StartAsync();
        await sessions.DeliverAsync(new ProcessSessionMessageEventArgs(incoming, receiver, default));
        await loop.StopAsync();
        await sessions.DeliverAsync(new ProcessSessionMessageEventArgs(incoming, receiver, default));
        receiver.Settlements.ShouldHaveSingleItem().ShouldBe("complete");
        subscriber.Seen.ShouldHaveSingleItem().ShouldBe(id);
        loop.Snapshot.State.ShouldBe(ReceiverState.Stopped);
    }

    private sealed class ManualSessionProcessor(ServiceBusClient client) : ServiceBusSessionProcessor(client, "orders",
        new ServiceBusSessionProcessorOptions { AutoCompleteMessages = false })
    {
        public override Task StartProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task StopProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeliverAsync(ProcessSessionMessageEventArgs args) => OnProcessSessionMessageAsync(args);
    }

    private sealed class SessionReceiver : ServiceBusSessionReceiver
    {
        public List<string> Settlements { get; } = new();

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            Settlements.Add("complete");
            return Task.CompletedTask;
        }

        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason,
            string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
        {
            Settlements.Add("dead-letter");
            return Task.CompletedTask;
        }
    }

    [MessageType("notice.servicebus.v2")]
    public sealed record Notice(Guid Id) : IEvent;
    [MessageType("notice.servicebus.v1")]
    public sealed record Earlier(Guid Id) : IEvent;
    public sealed record Submit : ICommand;
    public sealed record Lookup : IQuery<string>;

    private sealed class Factory(InMemoryServiceBusAdministrationClient admin) : ServiceBusAdministrationClientFactory
    {
        public override ServiceBusAdministrationClient Create(string connectionString) => admin;
    }

    private sealed class Subscriber : IEventHandler<Notice>
    {
        public List<Guid> Seen { get; } = new();

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            Seen.Add(context.Message.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly InMemoryServiceBusAdministrationClient _admin = new();
        private readonly Subscriber _board = new();
        private readonly Subscriber _mail = new();
        private ServiceProvider _provider = null!;

        public void GivenASessionBoardAndOrdinaryNotifications()
        {
            var services = new ServiceCollection();
            services.AddSingleton<ServiceBusAdministrationClientFactory>(new Factory(_admin));
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
                {
                    bus.Receive<Notice>().Endpoint("board").WithHandler(_ => _board).UseSessions()
                        .RequireHandler().From("orders", "board");
                    bus.Receive<Notice>().WithHandler(_ => _mail).Endpoint("mail")
                        .RequireHandler().From("orders", "mail");
                }).EnsureCreated();
                routes.EventContract<Notice>("board", contract =>
                {
                    contract.Alias("notice.servicebus.v1");
                    contract.Subject("order");
                });
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            _provider.GetServices<IEventHandler<Notice>>().ShouldBeEmpty();
        }

        public async Task WhenProvisioningTwice()
        {
            await _provider.EnsureServiceBusEntitiesCreatedAsync();
            await _provider.EnsureServiceBusEntitiesCreatedAsync();
        }

        public void ThenTheBoardSelectsBothVersionsForTheRequestedSubject()
        {
            _admin.SessionSubscriptions.ShouldHaveSingleItem().ShouldBe(("orders", "board"));
            var board = _admin.Subscriptions[("orders", "board")].Select(rule =>
                rule.Filter.ShouldBeOfType<CorrelationRuleFilter>().ApplicationProperties).ToList();
            board.Select(properties => properties["cloudEvents_type"]).ShouldBe(
                new object[] { "notice.servicebus.v1", "notice.servicebus.v2" }, ignoreOrder: true);
            board.All(properties => properties["cloudEvents_subject"].Equals("order")).ShouldBeTrue();
            _admin.Subscriptions[("orders", "mail")].ShouldHaveSingleItem().Filter
                .ShouldBeOfType<CorrelationRuleFilter>().ApplicationProperties.Count.ShouldBe(1);
        }

        public async Task AndEachSubscriptionResolvesOnlyItsOwnHandlers()
        {
            using var metadata = MessageScope.BeginEvent(new EventMetadata(DateTimeOffset.UtcNow,
                subject: "order", streamKey: "order-1", sequence: 1));
            var message = await new MessageEnvelopeFactory(new Uri("urn:sender"))
                .CreateAsync(new Notice(id), new SystemTextJsonMessageSerializer());
            foreach (var loop in _provider.GetServices<ServiceBusReceiveLoop>())
            {
                loop.ValidateHandlers();
                var properties = ServiceBusMessageFactory.Create(message);
                if (loop.UsesSessions)
                {
                    properties.ApplicationProperties["cloudEvents_type"] = "notice.servicebus.v1";
                    var session = new SessionReceiver();
                    foreach (var key in new[] { "wrong", "order-1" })
                    {
                        var incoming = ServiceBusModelFactory.ServiceBusReceivedMessage(body: properties.Body, messageId: properties.MessageId,
                            contentType: properties.ContentType, properties: properties.ApplicationProperties, sessionId: key);
                        await loop.HandleAsync(new ProcessSessionMessageEventArgs(incoming, session, default));
                    }
                    session.Settlements.ShouldBe(new[] { "dead-letter", "complete" });
                    continue;
                }
                var delivery = ServiceBusReceiveFixture.AsReceived(properties);
                var receiver = new RecordingServiceBusReceiver();
                await loop.HandleAsync(new ProcessMessageEventArgs(delivery, receiver, default));
                receiver.Settlements.ShouldHaveSingleItem().ShouldBe("completed");
            }
            _board.Seen.ShouldHaveSingleItem().ShouldBe(id);
            _mail.Seen.ShouldHaveSingleItem().ShouldBe(id);
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
