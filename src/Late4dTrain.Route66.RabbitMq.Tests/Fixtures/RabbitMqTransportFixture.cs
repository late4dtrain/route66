using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqTransportFixture
{
    // Well-formed but unreachable. Connections open on the first send, so none of these tests reach the network.
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private MakeDinner? _makeDinner;
    private DinnerIsReady? _dinnerIsReady;
    private const string HandledMessageId = "handled-message-id";
    private const string ConversationId = "conversation-id";
    private static readonly DateTimeOffset TomorrowEvening = new(2026, 10, 31, 19, 0, 0, TimeSpan.FromHours(1));

    private Func<Task>? _dispatchAction;
    private MessageEnvelope? _envelope;
    private BasicProperties? _properties;
    private bool[] _cancellationResults = Array.Empty<bool>();

    public void GivenRabbitMqRoutesUseAnInterceptingSerializer()
    {
        _services = new ServiceCollection();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMqOptions =>
            {
                rabbitMqOptions.Serializer = new InterceptingSerializer();
                rabbitMqOptions.Send<MakeDinner>().To("make-dinner");
                rabbitMqOptions.Publish<DinnerIsReady>().To("dinner-events");
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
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

    public void WhenCancellingAScheduledCommandAndAScheduledEvent()
    {
        var router = _serviceProvider!.GetRequiredService<IRoute66Router>();
        _cancellationResults = new[]
        {
            router.CancelScheduledSendAsync<MakeDinner>(Guid.NewGuid().ToString()).GetAwaiter().GetResult(),
            router.CancelScheduledPublishAsync<DinnerIsReady>(Guid.NewGuid().ToString()).GetAwaiter().GetResult()
        };
    }

    public void WhenCreatingTheRabbitMqMessage()
    {
        _envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(_makeDinner!, new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();
        _properties = RabbitMqMessageFactory.CreateProperties(_envelope);
    }

    public void WhenCreatingTheRabbitMqMessageScheduledForTomorrowEvening()
    {
        _envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(_makeDinner!, new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();
        _properties = RabbitMqMessageFactory.CreateProperties(_envelope, TomorrowEvening);
    }

    public void WhenCreatingTheRabbitMqMessageWhileHandlingAnotherMessage()
    {
        using (MessageScope.BeginHandling(new MessageMetadata(HandledMessageId, ConversationId, null)))
        {
            WhenCreatingTheRabbitMqMessage();
        }
    }

    public void ThenTheConfiguredSerializerShouldReceiveTheCommand()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowExactlyAsync<MessageInterceptedException>()
            .GetAwaiter()
            .GetResult()
            .Which.InterceptedMessage.Should().BeSameAs(_makeDinner);
    }

    public void ThenTheConfiguredSerializerShouldReceiveTheEvent()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowExactlyAsync<MessageInterceptedException>()
            .GetAwaiter()
            .GetResult()
            .Which.InterceptedMessage.Should().BeSameAs(_dinnerIsReady);
    }

    public void ThenTheBodyShouldBeTheCommandAndTheContentTypeItsMediaType()
    {
        _properties.Should().NotBeNull();

        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(_envelope!.Data.Span)).Should().Be(_makeDinner);
        _properties!.ContentType.Should().Be("application/json");
    }

    public void ThenTheCloudEventAttributesShouldBePrefixedHeaders()
    {
        _properties.Should().NotBeNull();
        var envelope = _envelope!;

        _properties!.Headers.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["cloudEvents_specversion"] = "1.0",
            ["cloudEvents_id"] = envelope.Id,
            ["cloudEvents_source"] = "https://late4dtrain.com/route66-tests",
            ["cloudEvents_type"] = "com.late4dtrain.dinner.make.v1",
            ["cloudEvents_time"] = envelope.Time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            // Sent outside any handler, so it starts its own conversation.
            ["cloudEvents_correlationid"] = envelope.Id
        });
    }

    public void ThenTheNativePropertiesShouldMatchTheEnvelope()
    {
        _properties.Should().NotBeNull();
        var properties = _properties!;
        var envelope = _envelope!;

        properties.MessageId.Should().Be(envelope.Id);
        properties.CorrelationId.Should().Be(envelope.Id);
        properties.Type.Should().Be("com.late4dtrain.dinner.make.v1");
        properties.Timestamp.UnixTime.Should().Be(envelope.Time.ToUnixTimeSeconds());
        properties.Persistent.Should().BeTrue();
    }

    public void ThenNeitherShouldHaveBeenCancelled()
    {
        _cancellationResults.Should().Equal(false, false);
    }

    public void ThenTheDeliveryTimeHeaderShouldBeTomorrowEveningAsALong()
    {
        _properties.Should().NotBeNull();

        _properties!.Headers.Should().ContainKey("x-opt-delivery-time")
            .WhoseValue.Should().BeOfType<long>().Which.Should().Be(TomorrowEvening.ToUnixTimeMilliseconds());
    }

    public void ThenItShouldContinueTheHandledMessagesConversation()
    {
        _properties.Should().NotBeNull();

        _properties!.Headers.Should().ContainKey("cloudEvents_causationid")
            .WhoseValue.Should().Be(HandledMessageId);
        _properties.Headers.Should().ContainKey("cloudEvents_correlationid")
            .WhoseValue.Should().Be(ConversationId);
        _properties.CorrelationId.Should().Be(ConversationId);
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;
}
