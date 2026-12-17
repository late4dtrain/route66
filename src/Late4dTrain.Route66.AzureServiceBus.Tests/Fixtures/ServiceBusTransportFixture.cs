using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusTransportFixture
{
    // Well-formed but fake. Service Bus clients connect lazily, so none of these tests reach the network.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private MakeDinner? _makeDinner;
    private DinnerIsReady? _dinnerIsReady;
    private const string HandledMessageId = "handled-message-id";
    private const string ConversationId = "conversation-id";
    private static readonly DateTimeOffset TomorrowEvening = new(2026, 10, 31, 19, 0, 0, TimeSpan.FromHours(1));

    private Func<Task>? _dispatchAction;
    private MessageEnvelope? _envelope;
    private ServiceBusMessage? _serviceBusMessage;
    private RecordingServiceBusSender? _sender;
    private ServiceBusCommandTransport? _commandTransport;
    private ServiceBusEventTransport? _eventTransport;
    private object? _scheduledMessage;
    private ScheduledMessage? _scheduled;
    private bool? _cancelled;

    public void GivenServiceBusRoutesUseAnInterceptingSerializer()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseAzureServiceBus(ConnectionString, azureServiceBusOptions =>
            {
                azureServiceBusOptions.Serializer = new InterceptingSerializer();
                azureServiceBusOptions.Send<MakeDinner>().To("make-dinner");
                azureServiceBusOptions.Publish<DinnerIsReady>().To("dinner-is-ready");
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
    }

    public void GivenATransportForMakeDinnerThatRecordsWhatItSends()
    {
        _sender = new RecordingServiceBusSender();
        _commandTransport = new ServiceBusCommandTransport(
            _sender, new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests")), new SystemTextJsonMessageSerializer());
    }

    public void GivenATransportForDinnerIsReadyThatRecordsWhatItSends()
    {
        _sender = new RecordingServiceBusSender();
        _eventTransport = new ServiceBusEventTransport(
            _sender, new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests")), new SystemTextJsonMessageSerializer());
    }

    public void GivenMakeDinnerCommand()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
    }

    public void WhenSendingMakeDinnerCommand()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
        var commandRouter = _serviceProvider!.GetRequiredService<ICommandRouter>();
        _dispatchAction = async () => await commandRouter.SendAsync(_makeDinner);
    }

    public void WhenPublishingDinnerIsReadyEvent()
    {
        _dinnerIsReady = new DinnerIsReady(Guid.NewGuid());
        var eventRouter = _serviceProvider!.GetRequiredService<IEventRouter>();
        _dispatchAction = async () => await eventRouter.PublishAsync(_dinnerIsReady);
    }

    public void WhenSchedulingMakeDinnerForTomorrowEvening()
    {
        var makeDinner = new MakeDinner(Guid.NewGuid());
        _scheduledMessage = makeDinner;
        _scheduled = _commandTransport!.ScheduleSendAsync(makeDinner, TomorrowEvening).GetAwaiter().GetResult();
    }

    public void WhenSchedulingDinnerIsReadyForTomorrowEvening()
    {
        var dinnerIsReady = new DinnerIsReady(Guid.NewGuid());
        _scheduledMessage = dinnerIsReady;
        _scheduled = _eventTransport!.SchedulePublishAsync(dinnerIsReady, TomorrowEvening).GetAwaiter().GetResult();
    }

    public void WhenCancellingAScheduledCommandWithAnIdFromAnotherTransport()
    {
        _cancelled = _commandTransport!.CancelScheduledSendAsync<MakeDinner>(Guid.NewGuid().ToString()).GetAwaiter().GetResult();
    }

    public void AndServiceBusHasAlreadyEnqueuedIt()
    {
        _sender!.ScheduledMessagesAreGone = true;
    }

    public void AndTheScheduledCommandIsCancelled()
    {
        _cancelled = _commandTransport!.CancelScheduledSendAsync<MakeDinner>(_scheduled!.Id).GetAwaiter().GetResult();
    }

    public void AndTheScheduledEventIsCancelled()
    {
        _cancelled = _eventTransport!.CancelScheduledPublishAsync<DinnerIsReady>(_scheduled!.Id).GetAwaiter().GetResult();
    }

    public void WhenCreatingTheServiceBusMessage()
    {
        _envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(_makeDinner!, new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();
        _serviceBusMessage = ServiceBusMessageFactory.Create(_envelope);
    }

    public void WhenCreatingTheServiceBusMessageWhileHandlingAnotherMessage()
    {
        using (MessageScope.BeginHandling(new MessageMetadata(HandledMessageId, ConversationId, null)))
        {
            WhenCreatingTheServiceBusMessage();
        }
    }

    public void ThenTheConfiguredSerializerShouldReceiveTheCommand()
    {
        _dispatchAction.ShouldNotBeNull();

        _dispatchAction!
            .ShouldThrowAsync<MessageInterceptedException>().GetAwaiter().GetResult().ShouldBeOfType<MessageInterceptedException>().InterceptedMessage.ShouldBeSameAs(_makeDinner);
    }

    public void ThenTheConfiguredSerializerShouldReceiveTheEvent()
    {
        _dispatchAction.ShouldNotBeNull();

        _dispatchAction!
            .ShouldThrowAsync<MessageInterceptedException>().GetAwaiter().GetResult().ShouldBeOfType<MessageInterceptedException>().InterceptedMessage.ShouldBeSameAs(_dinnerIsReady);
    }

    public void ThenServiceBusShouldHaveBeenAskedToEnqueueItAtThatTime()
    {
        _sender.ShouldNotBeNull();
        var scheduled = _sender!.ScheduledMessages.ShouldHaveSingleItem();

        scheduled.ScheduledEnqueueTime.ShouldBe(TomorrowEvening);
        scheduled.Message.ApplicationProperties!["cloudEvents_type"].ShouldBe(_scheduledMessage is MakeDinner ? "com.late4dtrain.dinner.make.v1" : typeof(DinnerIsReady).FullName);
        scheduled.Message.Body.ToString().ShouldBe(JsonSerializer.Serialize(_scheduledMessage, _scheduledMessage!.GetType()));
        _sender.SentMessages.ShouldBeEmpty();
    }

    public void ThenTheScheduledMessageIdShouldBeItsSequenceNumber()
    {
        _scheduled.ShouldNotBeNull();

        _scheduled!.Id.ShouldBe(_sender!.ScheduledMessages.Single().SequenceNumber.ToString());
        _scheduled.DeliverAt.ShouldBe(TomorrowEvening);
    }

    public void ThenCancellingShouldHaveReturned(bool expected)
    {
        _cancelled.ShouldBe(expected);
    }

    public void ThenServiceBusShouldHaveBeenAskedToCancelItsSequenceNumber()
    {
        _sender!.CancelledSequenceNumbers.ShouldBe(new[] { _sender.ScheduledMessages.Single().SequenceNumber });
    }

    public void ThenServiceBusShouldNotHaveBeenAskedToCancelAnything()
    {
        _sender!.CancelledSequenceNumbers.ShouldBeEmpty();
    }

    public void ThenTheBodyShouldBeTheCommandAndTheContentTypeItsMediaType()
    {
        _serviceBusMessage.ShouldNotBeNull();

        JsonSerializer.Deserialize<MakeDinner>(_serviceBusMessage!.Body.ToString()).ShouldBe(_makeDinner);
        _serviceBusMessage.ContentType.ShouldBe("application/json");
    }

    public void ThenTheCloudEventAttributesShouldBePrefixedApplicationProperties()
    {
        _serviceBusMessage.ShouldNotBeNull();
        var envelope = _envelope!;

        _serviceBusMessage!.ApplicationProperties.ShouldBe(new Dictionary<string, object>
        {
            ["cloudEvents_specversion"] = "1.0",
            ["cloudEvents_id"] = envelope.Id,
            ["cloudEvents_source"] = "https://late4dtrain.com/route66-tests",
            ["cloudEvents_type"] = "com.late4dtrain.dinner.make.v1",
            ["cloudEvents_time"] = envelope.Time.UtcDateTime,
            // Sent outside any handler, so it starts its own conversation.
            ["cloudEvents_correlationid"] = envelope.Id
        }, ignoreOrder: true);
        _serviceBusMessage.ApplicationProperties["cloudEvents_time"].ShouldBeOfType<DateTime>().Kind.ShouldBe(DateTimeKind.Utc);
    }

    public void ThenTheMessageIdAndCorrelationIdShouldMatchTheEnvelope()
    {
        _serviceBusMessage.ShouldNotBeNull();

        _serviceBusMessage!.MessageId.ShouldBe(_envelope!.Id);
        _serviceBusMessage.CorrelationId.ShouldBe(_envelope.Id);
    }

    public void ThenItShouldContinueTheHandledMessagesConversation()
    {
        _serviceBusMessage.ShouldNotBeNull();

        _serviceBusMessage!.ApplicationProperties!["cloudEvents_causationid"].ShouldBe(HandledMessageId);
        _serviceBusMessage.ApplicationProperties!["cloudEvents_correlationid"].ShouldBe(ConversationId);
        _serviceBusMessage.CorrelationId.ShouldBe(ConversationId);
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;
}
