using System.Text.Json;
using AutoFixture.Xunit2;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusOperationsTests
{
    private const string Namespace = "orders.servicebus.windows.net";

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ProbesStayLocalAndOnlyProvisioningUsesManagement(bool provision, Guid id)
    {
        await using var scenario = new Registration(id);
        this.Given(_ => scenario.GivenTwoRegistrations(provision))
            .When(_ => scenario.WhenReadingIdleProbes())
            .Then(_ => scenario.ThenClientsRemainUnresolved())
            .And(_ => scenario.AndCredentialsAreScopedToTheRegistrationAndProvider(provision))
            .BDDfy();
    }

    [Theory]
    [InlineData("https://orders.servicebus.windows.net")]
    [InlineData("orders.servicebus.windows.net/queue")]
    [InlineData("orders.servicebus.windows.net:5671")]
    [InlineData("orders_.servicebus.windows.net")]
    [InlineData("orders-.servicebus.windows.net")]
    [InlineData("orders.servicebus.windows.net.")]
    [InlineData("orders")]
    [InlineData("")]
    public void ATokenRegistrationRequiresANamespaceHost(string host)
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddRoute66(routes =>
            routes.UseAzureServiceBus(host, new OfflineCredential(), _ => { })));
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("factory")]
    [InlineData("admin")]
    [InlineData("adminFactory")]
    public void MissingCredentialsFailBeforeRegistrationCompletes(string missing)
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentNullException>(() => services.AddRoute66(routes =>
        {
            if (missing == "credential") routes.UseAzureServiceBus(Namespace, credential: null!, _ => { });
            if (missing == "factory") routes.UseAzureServiceBus(Namespace, credentialFactory: null!, _ => { });
            var registration = routes.UseAzureServiceBus(Namespace, new OfflineCredential(), _ => { });
            if (missing == "admin") registration.EnsureCreated(credential: null!);
            if (missing == "adminFactory") registration.EnsureCreated(credentialFactory: null!);
        }));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("admin")]
    [InlineData("ambiguous")]
    public void TokenRegistrationCannotBypassSafetyChecks(string conflict)
    {
        var services = new ServiceCollection();
        var settings = ServiceBusReceiveFixture.ReceiverSettings;
        var host = ServiceBusConnectionStringProperties.Parse(settings).Endpoint.Host;
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.UseAzureServiceBus(settings, bus => bus.Receive<Notice>().From("orders"));
            var registration = routes.UseAzureServiceBus(host, new OfflineCredential(), bus =>
            {
                if (conflict == "duplicate") bus.Receive<Notice>().From("ORDERS");
                if (conflict == "ambiguous") bus.ConnectionString = settings;
            });
            if (conflict == "admin") registration.EnsureCreated();
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedSendersAndReplyReceiversUseTheFullRegistration(bool token)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var cache = new ServiceBusClientCache(provider);
        var credential = new OfflineCredential();
        var first = token
            ? new Route66AzureServiceBusOptions { Namespace = Namespace, Credential = _ => credential }
            : new Route66AzureServiceBusOptions { ConnectionString = ServiceBusReceiveFixture.ReceiverSettings };
        var other = first.Snapshot();
        if (token) other.Credential = _ => new OfflineCredential();
        else other.ConfigureClient = options => options.Identifier = "different-options";

        var original = cache.GetClient(first);
        cache.GetClient(first).ShouldBeSameAs(original);
        cache.GetClient(other).ShouldNotBeSameAs(original);
        cache.GetAnswerSender(first, "answers").ShouldNotBeSameAs(cache.GetAnswerSender(other, "answers"));
        var metrics = new Diagnostics.Route66Metrics();
        cache.GetAnswerReceiver(first, "answers", null, metrics)
            .ShouldNotBeSameAs(cache.GetAnswerReceiver(other, "answers", null, metrics));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnencodableReplyFieldsCannotAliasAValidAddress(bool session)
    {
        var address = session ? "answers" : "answers\ud800";
        var policy = ServiceBusQueryReplies.Allow([address], allowSession: _ => true);
        policy.Allows(address, session ? "one\ud800" : "one").ShouldBeFalse();
    }

    [Theory]
    [InlineAutoData("denied")]
    [InlineAutoData("unknown")]
    [InlineAutoData("session")]
    [InlineAutoData("policy")]
    [InlineAutoData("missing")]
    public async Task DeniedRequestsCannotAllocateASenderOrPreventTheNextReply(string mode, Guid id)
    {
        var activations = 0;
        var allocations = 0;
        var handler = new LookupHandler("fail");
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<Lookup, string>>(_ => { activations++; return handler; });
        services.AddRoute66(_ => { });
        await using var provider = services.BuildServiceProvider();
        var session = id.ToString("N");
        var options = new Route66AzureServiceBusOptions
        {
            StrictReplies = new()
            {
                Queues = ["answers"],
                AllowSession = value => value == "throw" ? throw new IOException("private") : value == session,
                MapFailure = _ => new QueryFailure("invalid", "private\n")
            }
        };
        var serializer = new SystemTextJsonMessageSerializer();
        var processor = new ReceivedMessageProcessor(provider.GetMessageTypesByName([typeof(Lookup)]),
            serializer, provider.GetRequiredService<HandlerRunner>())
        { Replies = options.Snapshot().Replies };
        var sender = new RecordingServiceBusSender("answers");
        await using var loop = new ServiceBusReceiveLoop(new Processor(), processor, NullLogger.Instance,
            answerSenders: queue => { allocations++; queue.ShouldBe("answers"); return sender; });
        var sent = ServiceBusMessageFactory.Create(await new MessageEnvelopeFactory(new Uri("urn:caller"))
            .CreateAsync(new Lookup(id), serializer));
        var receiver = new RecordingServiceBusReceiver();
        var originalType = sent.ApplicationProperties["cloudEvents_type"];
        if (mode == "unknown") sent.ApplicationProperties["cloudEvents_type"] = "unknown";
        var denied = ServiceBusModelFactory.ServiceBusReceivedMessage(body: sent.Body, messageId: sent.MessageId,
            contentType: sent.ContentType, properties: sent.ApplicationProperties,
            replyTo: mode switch { "session" or "policy" => "answers", "missing" => null, _ => "private" },
            replyToSessionId: mode switch { "policy" => "throw", "session" => "invalid", _ => session });
        await loop.HandleAsync(new ProcessMessageEventArgs(denied, receiver, default));
        activations.ShouldBe(0);
        allocations.ShouldBe(0);
        receiver.Settlements.ShouldHaveSingleItem().ShouldBe("dead-lettered");
        receiver.DeadLetterDescription.ShouldBe("Query reply destination is not allowed.");

        sent.ApplicationProperties["cloudEvents_type"] = originalType;
        var allowed = ServiceBusModelFactory.ServiceBusReceivedMessage(body: sent.Body, messageId: sent.MessageId,
            contentType: sent.ContentType, properties: sent.ApplicationProperties, replyTo: "answers", replyToSessionId: session);
        await loop.HandleAsync(new ProcessMessageEventArgs(allowed, receiver, default));
        allocations.ShouldBe(1);
        activations.ShouldBe(1);
        receiver.Settlements.ShouldBe(new[] { "dead-lettered", "completed" });
        var answer = sender.SentMessages.ShouldHaveSingleItem();
        answer.Body.ToString().ShouldNotContain("private");
        JsonSerializer.Deserialize<QueryFailure>(answer.Body.ToString()).ShouldNotBeNull().ErrorType.ShouldBe("route66.query_failed");
    }

    [Theory]
    [InlineAutoData("wrong-queue")]
    [InlineAutoData("missing-queue")]
    [InlineAutoData("wrong-session")]
    [InlineAutoData("padded-session")]
    [InlineAutoData("missing-session")]
    [InlineAutoData("unknown")]
    [InlineAutoData("unreadable")]
    [InlineAutoData("permanent")]
    [InlineAutoData("fail")]
    [InlineAutoData("mapper")]
    [InlineAutoData("oversized")]
    [InlineAutoData("unencodable")]
    [InlineAutoData("deleted")]
    [InlineAutoData("transient")]
    [InlineAutoData("success")]
    public async Task AQueryCanOnlyReplyToAnApprovedSession(string mode, Guid id)
    {
        var services = new ServiceCollection();
        var handler = new LookupHandler(mode);
        services.AddSingleton<IQueryHandler<Lookup, string>>(handler);
        services.AddRoute66(_ => { });
        await using var provider = services.BuildServiceProvider();
        var allowed = new[] { "answers" };
        var processor = new ReceivedMessageProcessor(provider.GetMessageTypesByName([typeof(Lookup)]),
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>())
        {
            Replies = ServiceBusQueryReplies.Allow(allowed, mapFailure: error => mode switch
            {
                "mapper" => throw new InvalidOperationException("private"),
                "oversized" => new QueryFailure("private", new string('x', 513)),
                "unencodable" => new QueryFailure("private", "invalid\ud800"),
                _ => new QueryFailure(error is null ? "bad_request" : "failed", "Unable to answer.")
            })
        };
        allowed[0] = "other";
        var sent = ServiceBusMessageFactory.Create(await new MessageEnvelopeFactory(new Uri("urn:source"))
            .CreateAsync(new Lookup(id), new SystemTextJsonMessageSerializer()));
        if (mode == "unknown") sent.ApplicationProperties["cloudEvents_type"] = "private";
        var queue = mode switch { "wrong-queue" => "other", "missing-queue" => null, _ => "answers" };
        var session = mode switch
        {
            "wrong-session" => "other",
            "padded-session" => " " + id.ToString("N"),
            "missing-session" => null,
            _ => id.ToString("N")
        };
        var input = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: mode == "unreadable" ? BinaryData.FromString("private") : sent.Body,
            messageId: sent.MessageId, contentType: sent.ContentType, replyTo: queue, replyToSessionId: session,
            properties: sent.ApplicationProperties);
        var receiver = new RecordingServiceBusReceiver();
        var sender = new RecordingServiceBusSender("answers");
        if (mode is "deleted" or "transient")
            sender.FailWith = new ServiceBusException("unavailable", mode == "deleted"
                ? ServiceBusFailureReason.MessagingEntityNotFound : ServiceBusFailureReason.ServiceBusy);
        var destinations = new List<string>();
        await using var loop = new ServiceBusReceiveLoop(new Processor(), processor, NullLogger.Instance,
            answerSenders: destination => { destinations.Add(destination); return sender; });
        await loop.HandleAsync(new ProcessMessageEventArgs(input, receiver, default));

        var prohibited = mode.StartsWith("wrong-") || mode.StartsWith("missing-") || mode == "padded-session";
        handler.Calls.ShouldBe(prohibited || mode is "unknown" or "unreadable" ? 0 : 1);
        var expected = mode switch
        {
            "transient" => "abandoned",
            "success" or "mapper" or "oversized" or "unencodable" or "fail" => "completed",
            _ => "dead-lettered"
        };
        receiver.Settlements.ShouldHaveSingleItem().ShouldBe(expected);
        receiver.DeadLetterDescription?.ShouldNotContain("private");
        if (prohibited)
        {
            destinations.ShouldBeEmpty();
            return;
        }
        destinations.ShouldHaveSingleItem().ShouldBe("answers");
        if (mode is "deleted" or "transient") return;
        var answer = sender.SentMessages.ShouldHaveSingleItem();
        answer.SessionId.ShouldBe(session);
        if (mode == "success") return;
        answer.Body.ToString().ShouldNotContain("private");
        var failure = JsonSerializer.Deserialize<QueryFailure>(answer.Body.ToString()).ShouldNotBeNull();
        failure.ErrorType.ShouldBe(mode switch
        {
            "mapper" or "oversized" or "unencodable" => "route66.query_failed",
            "unknown" or "unreadable" => "bad_request",
            _ => "failed"
        });
    }

    private sealed record Notice : IEvent;
    private sealed record Lookup(Guid Id) : IQuery<string>;

    private sealed class Processor : ServiceBusProcessor
    {
        public override string EntityPath => "requests";
        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class LookupHandler(string mode) : IQueryHandler<Lookup, string>
    {
        public int Calls { get; private set; }
        public Task<string> HandleAsync(IQueryContext<Lookup> context, CancellationToken cancellationToken)
        {
            Calls++;
            return mode switch
            {
                "fail" or "mapper" or "oversized" or "unencodable" => throw new IOException("private"),
                "permanent" => throw new DeadLetterMessageException("private"),
                _ => Task.FromResult("ok")
            };
        }
    }

    private sealed class OfflineCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The test must not perform authentication.");
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The test must not perform authentication.");
    }

    private sealed class AdminFactory : ServiceBusAdministrationClientFactory
    {
        public List<TokenCredential> Used { get; } = new();
        public override ServiceBusAdministrationClient Create(string fullyQualifiedNamespace, TokenCredential credential)
        {
            fullyQualifiedNamespace.ShouldBe(Namespace);
            Used.Add(credential);
            return new InMemoryServiceBusAdministrationClient();
        }
    }

    private sealed class Registration(Guid id) : IAsyncDisposable
    {
        private readonly AdminFactory _admin = new();
        private readonly OfflineCredential _management = new();
        private readonly ServiceCollection _services = new();
        private readonly List<TokenCredential> _data = new();
        private readonly List<ServiceBusClientOptions> _clients = new();
        private ServiceProvider _provider = null!;
        private IReceiverProbe[] _probes = null!;

        public void GivenTwoRegistrations(bool provision)
        {
            _services.AddSingleton<ServiceBusAdministrationClientFactory>(_admin);
            _services.AddSingleton<TokenCredential, OfflineCredential>();
            _services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:consumer");
                var registration = routes.UseAzureServiceBus(Namespace, sp =>
                {
                    var credential = sp.GetRequiredService<TokenCredential>();
                    _data.Add(credential);
                    return credential;
                }, bus =>
                {
                    bus.ConfigureClient = _clients.Add;
                    bus.Publish<Notice>().To("orders");
                    bus.Receive<Notice>().Endpoint("board").From("orders", id.ToString());
                });
                if (provision) registration.EnsureCreated(_management);
                routes.UseAzureServiceBus(Namespace, new OfflineCredential(), bus =>
                {
                    bus.ConfigureClient = _clients.Add;
                    bus.Receive<Notice>().From("mail");
                });
            });
            _provider = _services.BuildServiceProvider(validateScopes: true);
        }

        public void WhenReadingIdleProbes() => _probes = _provider.GetServices<IReceiverProbe>().ToArray();

        public void ThenClientsRemainUnresolved()
        {
            _probes.Length.ShouldBe(2);
            _probes[0].EndpointId.ShouldBe("board");
            _probes[1].EndpointId.ShouldBeNull();
            _probes.ShouldAllBe(probe => probe.ActiveCallbacks == 0 && probe.Snapshot.State == ReceiverState.Stopped);
            _probes.ShouldAllBe(probe => ((IReceivePathProbe)probe).ReceivePath == null);
            _clients.ShouldBeEmpty();
            _data.ShouldBeEmpty();
            _admin.Used.ShouldBeEmpty();
        }

        public async Task AndCredentialsAreScopedToTheRegistrationAndProvider(bool provision)
        {
            var loops = _provider.GetServices<ServiceBusReceiveLoop>().ToArray();
            _probes[0].Snapshot.ShouldBeSameAs(loops[0].Snapshot);
            _probes[1].Snapshot.ShouldBeSameAs(loops[1].Snapshot);
            ((IReceivePathProbe)_probes[0]).ReceivePath.ShouldBeSameAs(loops[0].ReceivePath);
            ((IReceivePathProbe)_probes[1]).ReceivePath.ShouldBeSameAs(loops[1].ReceivePath);
            _provider.GetRequiredService<IRoute66Router>();
            _clients.Count.ShouldBe(2);
            _data.ShouldHaveSingleItem();
            _admin.Used.ShouldBeEmpty();
            await _provider.EnsureServiceBusEntitiesCreatedAsync();
            _admin.Used.Count.ShouldBe(provision ? 1 : 0);
            if (provision) _admin.Used.Single().ShouldBeSameAs(_management);

            await using var second = _services.BuildServiceProvider();
            second.GetServices<ServiceBusReceiveLoop>().Count().ShouldBe(2);
            second.GetServices<IReceiverProbe>().First().Snapshot.ShouldNotBeSameAs(_probes[0].Snapshot);
            _data.Count.ShouldBe(2);
            _data[1].ShouldNotBeSameAs(_data[0]);
            _clients.Distinct().Count().ShouldBe(4);
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }
}
