using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusLoggingFixture
{
    // Well-formed but fake. The receive loop is handed messages directly, so nothing reaches the network.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    // In the message only: nothing Route66 logs may contain it.
    private const string GuestAllergy = "allergic-to-peanuts-4711";

    private static readonly MessageEnvelopeFactory EnvelopeFactory = new(new Uri("https://late4dtrain.com/route66-tests"));

    private readonly FakeLogger _transportLogger = new();
    private readonly RecordingServiceBusSender _queueSender = new("make-dinner");
    private readonly RecordingServiceBusSender _topicSender = new("dinner-events");
    private readonly RecordingServiceBusReceiver _receiver = new();
    private ServiceProvider? _serviceProvider;
    private ServiceBusCommandTransport? _commandTransport;
    private ServiceBusEventTransport? _eventTransport;
    private ScheduledMessage? _scheduled;
    private string? _deliveredMessageId;

    public void GivenTransportsForAQueueAndATopic()
    {
        var serializer = new SystemTextJsonMessageSerializer();
        _commandTransport = new ServiceBusCommandTransport(_queueSender, EnvelopeFactory, serializer, _transportLogger);
        _eventTransport = new ServiceBusEventTransport(_topicSender, EnvelopeFactory, serializer, _transportLogger);
    }

    public void GivenAnApplicationThatReceivesMakeDinnerFromAQueue()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddFakeLogging());
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(route66Options =>
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Receive<MakeDinner>().From("make-dinner")));
        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenMakeDinnerIsSentAndDinnerIsReadyPublished()
    {
        _commandTransport!.SendAsync(new MakeDinner(Guid.NewGuid(), GuestAllergy)).GetAwaiter().GetResult();
        _eventTransport!.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenMakeDinnerIsScheduledAndCancelledTwice()
    {
        _scheduled = _commandTransport!.ScheduleSendAsync(new MakeDinner(Guid.NewGuid(), GuestAllergy), DateTimeOffset.UtcNow.AddHours(1)).GetAwaiter().GetResult();
        _commandTransport.CancelScheduledSendAsync<MakeDinner>(_scheduled.Id).GetAwaiter().GetResult();
        _queueSender.ScheduledMessagesAreGone = true;
        _commandTransport.CancelScheduledSendAsync<MakeDinner>(_scheduled.Id).GetAwaiter().GetResult();
    }

    // Sent by another application's handler, so it arrives with that conversation's IDs.
    public void WhenMakeDinnerSentFromAnotherApplicationsHandlerArrives()
    {
        var sender = new RecordingServiceBusSender("make-dinner");
        var transport = new ServiceBusCommandTransport(sender, EnvelopeFactory, new SystemTextJsonMessageSerializer());
        using (MessageScope.BeginHandling(new MessageMetadata("senders-message-id", "senders-conversation", null)))
        {
            transport.SendAsync(new MakeDinner(Guid.NewGuid(), GuestAllergy)).GetAwaiter().GetResult();
        }

        var sent = sender.SentMessages.Single();
        _deliveredMessageId = sent.MessageId;
        Deliver(ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: sent.Body,
            messageId: sent.MessageId,
            correlationId: sent.CorrelationId,
            contentType: sent.ContentType,
            properties: sent.ApplicationProperties));
    }

    public void WhenAMessageThatIsntACloudEventArrives()
    {
        Deliver(ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"), messageId: "plain-message", contentType: "application/json"));
    }

    public void ThenTheSendAndThePublishShouldBeLoggedAtDebugWithWhereTheyWent()
    {
        var sentId = _queueSender.SentMessages.Single().MessageId;
        var publishedId = _topicSender.SentMessages.Single().MessageId;

        _transportLogger.Collector.GetSnapshot()
            .Select(record => (record.Id.Id, record.Id.Name, record.Level, record.Message))
            .ShouldBe(new (int, string?, LogLevel, string)[]
        {
            (3001, "CommandSent", LogLevel.Debug, $"Sent {typeof(MakeDinner).FullName} {sentId} to queue make-dinner."),
            (3002, "EventPublished", LogLevel.Debug, $"Published {typeof(DinnerIsReady).FullName} {publishedId} to topic dinner-events.")
        });
    }

    public void ThenTheScheduleTheCancellationAndTheFailedCancellationShouldBeLogged()
    {
        var sequenceNumber = _scheduled!.Id;

        _transportLogger.Collector.GetSnapshot()
            .Select(record => (record.Id.Id, record.Id.Name, record.GetStructuredStateValue("SequenceNumber") ?? record.GetStructuredStateValue("ScheduledMessageId")))
            .ShouldBe(new (int, string?, string?)[]
        {
            (3003, "MessageScheduled", sequenceNumber),
            (3004, "ScheduledMessageCancelled", sequenceNumber),
            (3005, "ScheduledMessageNotCancelled", sequenceNumber)
        });
    }

    public void ThenTheHandlersLogShouldCarryTheSendersConversation()
    {
        var handlerLog = Logs.Where(record => record.Message == "Making dinner.").ShouldHaveSingleItem();
        var scope = handlerLog.Scopes.OfType<IReadOnlyList<KeyValuePair<string, object?>>>().ShouldHaveSingleItem();

        scope.ShouldContain(new KeyValuePair<string, object?>("MessageId", _deliveredMessageId));
        scope.ShouldContain(new KeyValuePair<string, object?>("CorrelationId", "senders-conversation"));
        scope.ShouldContain(new KeyValuePair<string, object?>("CausationId", "senders-message-id"));
    }

    public void ThenTheDeadLetteringShouldBeLoggedAsAWarningWithTheReason()
    {
        var record = Logs.Where(log => log.Id.Id == 3013).ShouldHaveSingleItem();

        record.Level.ShouldBe(LogLevel.Warning);
        record.Category.ShouldBe(typeof(ServiceBusReceiveLoop).FullName);
        record.GetStructuredStateValue("MessageId").ShouldBe("plain-message");
        record.GetStructuredStateValue("EntityPath").ShouldBe("make-dinner");
        record.GetStructuredStateValue("Reason").ShouldNotBeNullOrEmpty();
        record.GetStructuredStateValue("Reason").ShouldBe(_receiver.DeadLetterDescription);
    }

    public void ThenNoLogShouldContainTheMessagesContent()
    {
        var applicationLogs = _serviceProvider is null ? Array.Empty<FakeLogRecord>() : Logs;
        foreach (var record in applicationLogs.Concat(_transportLogger.Collector.GetSnapshot()))
        {
            record.Message.ShouldNotContain(GuestAllergy, Case.Sensitive);
            record.Scopes.Select(scope => scope?.ToString()).ShouldNotContain(scope => scope != null && scope.Contains(GuestAllergy));
        }
    }

    private IReadOnlyList<FakeLogRecord> Logs => _serviceProvider!.GetFakeLogCollector().GetSnapshot();

    private void Deliver(ServiceBusReceivedMessage message)
    {
        var receiveLoop = _serviceProvider!.GetServices<ServiceBusReceiveLoop>().Single();

        receiveLoop.HandleAsync(new ProcessMessageEventArgs(message, _receiver, CancellationToken.None)).GetAwaiter().GetResult();
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId, string GuestAllergy) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ILogger<MakeDinnerHandler> _logger;

        public MakeDinnerHandler(ILogger<MakeDinnerHandler> logger)
        {
            _logger = logger;
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _logger.LogInformation("Making dinner.");
            return Task.CompletedTask;
        }
    }
}
