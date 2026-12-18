using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// A front of house that asks, and a kitchen that answers, without a namespace: the asking side's sender and answer
// receiver, and the answering side's answer senders, are test doubles, and messages are handed over directly.
public class ServiceBusQueryFixture
{
    // Well-formed but fake. Clients connect lazily, and nothing here starts a processor.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private const string GetDinnerType = "com.late4dtrain.queries.dinner.get.v1";
    private const string AnswerQueue = "front-of-house-answers";
    private const string SessionId = "front-of-house-session";
    private static readonly Guid DinnerId = Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly SystemTextJsonMessageSerializer _serializer = new();
    private readonly MessageEnvelopeFactory _frontOfHouse = new(new Uri("https://late4dtrain.com/front-of-house"));
    private readonly MessageEnvelopeFactory _kitchen = new(new Uri("https://late4dtrain.com/kitchen"));
    private readonly RecordingServiceBusSender _querySender = new("kitchen-queries");
    private readonly RecordingServiceBusReceiver _receiver = new();
    private readonly Dictionary<string, RecordingServiceBusSender> _answerSenders = new();
    private readonly InMemoryServiceBusAdministrationClient _namespace = new();
    private readonly ServiceCollection _services = new();
    private readonly FakeLogger _logger = new();
    private UnstartedSessionProcessor? _answerProcessor;
    private ServiceBusAnswerReceiver? _answers;
    private ServiceBusQueryTransport? _transport;
    private ServiceBusReceiveLoop? _receiveLoop;
    private ServiceProvider? _serviceProvider;
    private IConfiguration? _configuration;
    private Task<DinnerView?>? _asking;
    private MessageEnvelope? _cancelledQuery;
    private MessageEnvelope? _deliveredQuery;
    private Action? _action;

    public void GivenAFrontOfHouseThatQueriesTheKitchen()
    {
        _answerProcessor = new UnstartedSessionProcessor(new ServiceBusClient(ConnectionString), AnswerQueue);
        _answers = new ServiceBusAnswerReceiver(_answerProcessor, SessionId, new PendingQueries(), _logger);
        _transport = new ServiceBusQueryTransport(_querySender, _answers, _frontOfHouse, _serializer, Timeout);
    }

    public void GivenTheAnswerReceiverIsSlowToStart()
    {
        _answerProcessor!.StartHeldUntil = new TaskCompletionSource();
    }

    public async Task GivenTheFirstQueryWasCancelledAfterSending()
    {
        await _answers!.EnsureStartedAsync();
        using var caller = new CancellationTokenSource();
        var asking = _transport!.QueryAsync<GetDinner, DinnerView?>(new GetDinner(DinnerId, false), caller.Token);
        _querySender.SentMessages.TryDequeue(out var sent).ShouldBeTrue();
        _cancelledQuery = ServiceBusMessageReader.TryRead(AsReceived(sent!), out _).ShouldNotBeNull();
        caller.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(2)));
        _answers.Pending.Count.ShouldBe(0);
    }

    public void GivenTheNamespaceCantBeReached()
    {
        _querySender.FailWith = new ServiceBusException("The namespace can't be reached.", ServiceBusFailureReason.ServiceCommunicationProblem);
    }

    public void GivenTheReplyCannotBeSent()
    {
        AnswerSender(AnswerQueue).FailWith = new ServiceBusException("Reply failed.", ServiceBusFailureReason.ServiceCommunicationProblem);
    }

    public void GivenAKitchenThatAnswersGetDinnerFromAQueue()
    {
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
        services.AddRoute66(route66Options => route66Options.Source = new Uri("https://late4dtrain.com/kitchen"));
        var serviceProvider = services.BuildServiceProvider();

        _receiveLoop = new ServiceBusReceiveLoop(
            new ServiceBusClient(ConnectionString).CreateProcessor("kitchen-queries"),
            new ReceivedMessageProcessor(
                new Dictionary<string, Type> { [GetDinnerType] = typeof(GetDinner) },
                _serializer,
                serviceProvider.GetRequiredService<HandlerRunner>(),
                answerFactory: serviceProvider.GetRequiredService<MessageEnvelopeFactory>()),
            _logger,
            answerSenders: AnswerSender);
    }

    public void GivenAnApplicationThatQueriesOneQueueAndAnswersFromAnotherWithEnsureCreated()
    {
        _services.AddSingleton<ServiceBusAdministrationClientFactory>(new InMemoryNamespaceFactory(_namespace));
        _services.AddTransient<IQueryHandler<GetMenu, IReadOnlyList<string>>, GetMenuHandler>();
        _services.AddRoute66(route66Options => route66Options.UseAzureServiceBus(ConnectionString, serviceBus =>
        {
            serviceBus.AnswerQueue = AnswerQueue;
            serviceBus.Query<GetDinner>().To("kitchen-queries");
            serviceBus.Receive<GetMenu>().From("bar-queries");
        }).EnsureCreated());
    }

    public void GivenTheAnswerQueueAlreadyExistsWithoutSessions()
    {
        _namespace.Queues.Add(AnswerQueue);
    }

    public void GivenAppSettings(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    public void WhenItAsksForADinner()
    {
        _asking = _transport!.QueryAsync<GetDinner, DinnerView?>(new GetDinner(DinnerId, KitchenClosed: false));
        WaitUntil(() => _querySender.SentMessages.Count > 0 || _asking.IsCompleted);
    }

    // The second query asks while the first is still starting the answer receiver, then both go on once it has started.
    public void WhenItAsksForTwoDinnersWhileTheAnswerReceiverIsStarting()
    {
        _asking = _transport!.QueryAsync<GetDinner, DinnerView?>(new GetDinner(DinnerId, KitchenClosed: false));
        _transport.QueryAsync<GetDinner, DinnerView?>(new GetDinner(Guid.NewGuid(), KitchenClosed: false));
        _answerProcessor!.StartHeldUntil!.SetResult();
        WaitUntil(() => _querySender.SentMessages.Count == 2);
    }

    public void WhenTheKitchensAnswerArrives()
    {
        DeliverAnswer(_kitchen.CreateAnswerAsync(SentQuery(), new DinnerView(DinnerId, "Risotto"), _serializer).GetAwaiter().GetResult());
    }

    public async Task WhenTheCancelledQueryIsAnswered()
    {
        DeliverAnswer(await _kitchen.CreateAnswerAsync(_cancelledQuery!, new DinnerView(DinnerId, "Late"), _serializer));
    }

    public void ThenOnlyTheNewQueryShouldStillBeWaiting()
    {
        _asking!.IsCompleted.ShouldBeFalse();
        _answers!.Pending.Count.ShouldBe(1);
    }

    public void ThenTheNextAnswerShouldCompleteTheNewQuery()
    {
        WhenTheKitchensAnswerArrives();
        ThenItShouldGetTheDinner();
        _answers!.Pending.Count.ShouldBe(0);
    }

    public void WhenTheKitchenAnswersWithAFailure()
    {
        DeliverAnswer(_kitchen.CreateFailedAnswerAsync(SentQuery(), "System.InvalidOperationException", "The kitchen is closed.", _serializer).GetAwaiter().GetResult());
    }

    public void WhenAnUnsupportedBodyArrivesAsAnAnswer(AmqpMessageBodyType type)
    {
        _answers!.HandleAsync(new ProcessSessionMessageEventArgs(UnsupportedAmqpMessage.Create(type), new UnusedSessionReceiver(), CancellationToken.None))
            .GetAwaiter().GetResult();
    }

    public void WhenAMessageWithoutCloudEventsPropertiesArrivesAsAnAnswer()
    {
        var plain = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"), messageId: "plain-message", sessionId: SessionId);
        _answers!.HandleAsync(new ProcessSessionMessageEventArgs(plain, new UnusedSessionReceiver(), CancellationToken.None)).GetAwaiter().GetResult();
    }

    public void WhenGetDinnerArrivesWithAnAnswerAddress()
    {
        DeliverQuery(new GetDinner(DinnerId, KitchenClosed: false), withAnswerAddress: true);
    }

    public void WhenGetDinnerArrivesWhileTheKitchenIsClosed()
    {
        DeliverQuery(new GetDinner(DinnerId, KitchenClosed: true), withAnswerAddress: true);
    }

    public void WhenAPermanentlyRejectedQueryArrives()
    {
        DeliverQuery(new GetDinner(DinnerId, KitchenClosed: false, Reject: true), withAnswerAddress: true);
    }

    public void WhenGetDinnerArrivesWithoutAnAnswerAddress()
    {
        DeliverQuery(new GetDinner(DinnerId, KitchenClosed: false), withAnswerAddress: false);
    }

    public void WhenAQueryOfAnotherTypeArrivesWithAnAnswerAddress()
    {
        DeliverQuery(new GetMenu(), withAnswerAddress: true);
    }

    public void WhenAQueryIsRoutedWithoutAnAnswerQueue()
    {
        _action = () => new ServiceCollection().AddRoute66(route66Options =>
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Query<GetDinner>().To("kitchen-queries")));
    }

    public void WhenAQueryIsReceivedFromATopicSubscription()
    {
        _action = () => new ServiceCollection().AddRoute66(route66Options =>
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Receive<GetDinner>().From("dinner-events", "kitchen")));
    }

    public void WhenTheApplicationStarts()
    {
        WhenTheApplicationIsStarting();
        _action!();
    }

    // Only the first hosted service, which creates the entities: the receive loop would try to reach the fake namespace.
    public void WhenTheApplicationIsStarting()
    {
        _serviceProvider = _services.BuildServiceProvider();
        _action = () => _serviceProvider.GetServices<IHostedService>().First().StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void WhenAddingRoute66FromConfiguration()
    {
        _services.AddTransient<IQueryHandler<GetMenu, IReadOnlyList<string>>, GetMenuHandler>();
        _action = () => _services.AddRoute66(_configuration!, route66 => route66.UseAzureServiceBus());
    }

    public void WhenRoute66IsAddedFromConfiguration()
    {
        WhenAddingRoute66FromConfiguration();
        _action!();
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void ThenTheQueryShouldNameTheAnswerQueueAndSessionAndLiveAsLongAsTheTimeout()
    {
        var sent = _querySender.SentMessages.ShouldHaveSingleItem();

        sent.ReplyTo.ShouldBe(AnswerQueue);
        sent.ReplyToSessionId.ShouldBe(SessionId);
        sent.TimeToLive.ShouldBe(Timeout);
        sent.ApplicationProperties["cloudEvents_type"].ShouldBe(GetDinnerType);
    }

    public void ThenTheAnswerReceiverShouldHaveStartedOnce()
    {
        _answerProcessor!.StartCount.ShouldBe(1);
    }

    public void ThenBothQueriesShouldHaveBeenSent()
    {
        _querySender.SentMessages.Count().ShouldBe(2);
    }

    public void ThenItShouldGetTheDinner()
    {
        _asking!.GetAwaiter().GetResult().ShouldBe(new DinnerView(DinnerId, "Risotto"));
    }

    public void ThenItShouldFailWithTheKitchensError()
    {
        var exception = Asking().ShouldThrow<QueryFailedException>();

        exception.ErrorType.ShouldBe("System.InvalidOperationException");
        exception.ErrorMessage.ShouldBe("The kitchen is closed.");
        exception.AnsweredBy.ShouldBe("https://late4dtrain.com/kitchen");
    }

    public void ThenItShouldFailWithTheSendersErrorAndNothingShouldBeWaiting()
    {
        Asking().ShouldThrow<ServiceBusException>().Message.ShouldStartWith("The namespace can't be reached.");
        _answers!.Pending.Count.ShouldBe(0);
    }

    public void ThenItShouldBeIgnoredWithAWarning()
    {
        var record = _logger.Collector.GetSnapshot().Where(log => log.Id.Id == 3017).ShouldHaveSingleItem();

        record.Level.ShouldBe(LogLevel.Warning);
        record.GetStructuredStateValue("MessageId").ShouldBe("plain-message");
        record.GetStructuredStateValue("AnswerQueue").ShouldBe(AnswerQueue);
    }

    public void ThenTheAnswerShouldGoToTheAnswerQueueInTheAskersSession()
    {
        var answer = SentAnswer();

        answer.SessionId.ShouldBe(SessionId);
        answer.TimeToLive.ShouldBe(Timeout);
    }

    public void ThenTheAnswerShouldCarryTheDinner()
    {
        var answer = SentAnswer();

        answer.ApplicationProperties["cloudEvents_type"].ShouldBe(GetDinnerType + ".answered");
        answer.ApplicationProperties["cloudEvents_causationid"].ShouldBe(_deliveredQuery!.Id);
        answer.ApplicationProperties["cloudEvents_source"].ShouldBe("https://late4dtrain.com/kitchen");
        answer.Body.ToObjectFromJson<DinnerView>().ShouldBe(new DinnerView(DinnerId, "Risotto"));
    }

    public void ThenTheAnswerShouldBeAFailure(string errorType)
    {
        var answer = SentAnswer();

        answer.ApplicationProperties["cloudEvents_type"].ShouldBe(_deliveredQuery!.Type + ".failed");
        JsonSerializer.Deserialize<QueryFailure>(answer.Body.ToMemory().Span)!.ErrorType.ShouldBe(errorType);
    }

    public void ThenTheQueryShouldBe(string settlement)
    {
        _receiver.Settlements.ShouldBe(new[] { settlement });
    }

    public void ThenTheRejectionShouldBePreservedAndTheFailedReplyLogged()
    {
        _receiver.DeadLetterDescription.ShouldBe("This dinner is unavailable.");
        var failure = _logger.Collector.GetSnapshot().Where(log => log.Id.Id == 3018).ShouldHaveSingleItem();
        failure.Exception.ShouldBeSameAs(AnswerSender(AnswerQueue).FailWith);
        failure.GetStructuredStateValue("MessageId").ShouldBe(_deliveredQuery!.Id);
    }

    public void ThenNoAnswerShouldBeSentAndTheMissingAddressLogged()
    {
        _answerSenders.ShouldBeEmpty();

        var record = _logger.Collector.GetSnapshot().Where(log => log.Id.Id == 3015).ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Warning);
        record.GetStructuredStateValue("MessageId").ShouldBe(_deliveredQuery!.Id);
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    public void ThenTheQueuesAndTheAnswerQueueWithSessionsShouldBeCreated()
    {
        _namespace.Created.ShouldBe(new[] { "queue kitchen-queries", "queue bar-queries", $"queue {AnswerQueue} with sessions" }, ignoreOrder: true);
    }

    public void ThenEnsureCreatedShouldCreateBothQueuesAndTheAnswerQueue()
    {
        var entities = _serviceProvider!.GetServices<ServiceBusEntities>().ShouldHaveSingleItem();

        entities.QueueNames.ShouldBe(new[] { "kitchen-queries", "bar-queries" }, ignoreOrder: true);
        entities.AnswerQueueName.ShouldBe(AnswerQueue);
        _serviceProvider!.GetServices<ServiceBusReceiveLoop>().ShouldHaveSingleItem();
    }

    private Action Asking()
    {
        return () => _asking!.GetAwaiter().GetResult();
    }

    private MessageEnvelope SentQuery()
    {
        return ServiceBusMessageReader.TryRead(AsReceived(_querySender.SentMessages.Single()), out _)!;
    }

    private ServiceBusMessage SentAnswer()
    {
        return _answerSenders![AnswerQueue].SentMessages.ShouldHaveSingleItem();
    }

    private RecordingServiceBusSender AnswerSender(string queueName)
    {
        if (!_answerSenders.TryGetValue(queueName, out var sender))
        {
            sender = new RecordingServiceBusSender(queueName);
            _answerSenders.Add(queueName, sender);
        }

        return sender;
    }

    private void DeliverAnswer(MessageEnvelope answer)
    {
        var message = ServiceBusMessageFactory.Create(answer);
        message.SessionId = SessionId;
        _answers!.HandleAsync(new ProcessSessionMessageEventArgs(AsReceived(message), new UnusedSessionReceiver(), CancellationToken.None)).GetAwaiter().GetResult();
    }

    // Built as the asking side would send it, from an HTTP request's conversation.
    private void DeliverQuery<TQuery>(TQuery query, bool withAnswerAddress) where TQuery : IMessage
    {
        using (MessageScope.BeginConversation("conversation-from-request"))
        {
            _deliveredQuery = _frontOfHouse.CreateAsync(query, _serializer).GetAwaiter().GetResult();
        }

        var message = ServiceBusMessageFactory.Create(_deliveredQuery);
        if (withAnswerAddress)
        {
            message.ReplyTo = AnswerQueue;
            message.ReplyToSessionId = SessionId;
            message.TimeToLive = Timeout;
        }

        _receiveLoop!.HandleAsync(new ProcessMessageEventArgs(AsReceived(message), _receiver, CancellationToken.None)).GetAwaiter().GetResult();
    }

    // What the receiving side gets for a message the sending side built.
    private static ServiceBusReceivedMessage AsReceived(ServiceBusMessage sent)
    {
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: sent.Body,
            messageId: sent.MessageId,
            sessionId: sent.SessionId,
            replyToSessionId: sent.ReplyToSessionId,
            timeToLive: sent.TimeToLive,
            correlationId: sent.CorrelationId,
            contentType: sent.ContentType,
            replyTo: sent.ReplyTo,
            properties: sent.ApplicationProperties);
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            Thread.Sleep(5);
        }
    }

    [MessageType(GetDinnerType)]
    public sealed record GetDinner(Guid DinnerId, bool KitchenClosed, bool Reject = false) : IQuery<DinnerView?>;

    [MessageType("com.late4dtrain.queries.menu.get.v1")]
    public sealed record GetMenu : IQuery<IReadOnlyList<string>>;

    public sealed record DinnerView(Guid DinnerId, string Dish);

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, DinnerView?>
    {
        public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            if (context.Query.Reject)
            {
                throw new DeadLetterMessageException("This dinner is unavailable.");
            }

            if (context.Query.KitchenClosed)
            {
                throw new InvalidOperationException("The kitchen is closed.");
            }

            return Task.FromResult<DinnerView?>(new DinnerView(context.Query.DinnerId, "Risotto"));
        }
    }

    public sealed class GetMenuHandler : IQueryHandler<GetMenu, IReadOnlyList<string>>
    {
        public Task<IReadOnlyList<string>> HandleAsync(IQueryContext<GetMenu> context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>(new[] { "Risotto" });
        }
    }

    private sealed class InMemoryNamespaceFactory : ServiceBusAdministrationClientFactory
    {
        private readonly InMemoryServiceBusAdministrationClient _client;

        public InMemoryNamespaceFactory(InMemoryServiceBusAdministrationClient client)
        {
            _client = client;
        }

        public override ServiceBusAdministrationClient Create(string connectionString)
        {
            return _client;
        }
    }
}
