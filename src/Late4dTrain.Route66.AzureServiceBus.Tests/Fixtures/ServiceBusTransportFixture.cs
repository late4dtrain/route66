using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;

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

    private Func<Task>? _dispatchAction;
    private MessageEnvelope? _envelope;
    private ServiceBusMessage? _serviceBusMessage;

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
        using (MessageContext.Begin(HandledMessageId))
        {
            WhenCreatingTheServiceBusMessage();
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
        _serviceBusMessage.Should().NotBeNull();

        JsonSerializer.Deserialize<MakeDinner>(_serviceBusMessage!.Body.ToString()).Should().Be(_makeDinner);
        _serviceBusMessage.ContentType.Should().Be("application/json");
    }

    public void ThenTheCloudEventAttributesShouldBePrefixedApplicationProperties()
    {
        _serviceBusMessage.Should().NotBeNull();
        var envelope = _envelope!;

        _serviceBusMessage!.ApplicationProperties.Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["cloudEvents_specversion"] = "1.0",
            ["cloudEvents_id"] = envelope.Id,
            ["cloudEvents_source"] = "https://late4dtrain.com/route66-tests",
            ["cloudEvents_type"] = "com.late4dtrain.dinner.make.v1",
            ["cloudEvents_time"] = envelope.Time.UtcDateTime,
            ["cloudEvents_correlationid"] = _makeDinner!.CorrelationId.ToString()
        });
        _serviceBusMessage.ApplicationProperties["cloudEvents_time"].Should().BeOfType<DateTime>()
            .Which.Kind.Should().Be(DateTimeKind.Utc);
    }

    public void ThenTheMessageIdAndCorrelationIdShouldMatchTheEnvelope()
    {
        _serviceBusMessage.Should().NotBeNull();

        _serviceBusMessage!.MessageId.Should().Be(_envelope!.Id);
        _serviceBusMessage.CorrelationId.Should().Be(_makeDinner!.CorrelationId.ToString());
    }

    public void ThenTheCausationIdShouldBeTheHandledMessageId()
    {
        _serviceBusMessage.Should().NotBeNull();

        _serviceBusMessage!.ApplicationProperties.Should().ContainKey("cloudEvents_causationid")
            .WhoseValue.Should().Be(HandledMessageId);
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }
}
