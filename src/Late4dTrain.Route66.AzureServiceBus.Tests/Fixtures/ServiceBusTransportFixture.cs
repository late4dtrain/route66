using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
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
    private Func<Task>? _dispatchAction;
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
        _serviceBusMessage = ServiceBusMessageFactory
            .CreateAsync(_makeDinner!, new SystemTextJsonMessageSerializer(), CancellationToken.None)
            .GetAwaiter()
            .GetResult();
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

    public void ThenTheMessageShouldCarryTheCommandItsCorrelationIdAndItsType()
    {
        _serviceBusMessage.Should().NotBeNull();
        var makeDinner = _makeDinner!;

        _serviceBusMessage!.CorrelationId.Should().Be(makeDinner.CorrelationId.ToString());
        _serviceBusMessage.ApplicationProperties["Route66MessageType"].Should().Be(
            "Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures.ServiceBusTransportFixture+MakeDinner, Late4dTrain.Route66.AzureServiceBus.Tests");
        JsonSerializer.Deserialize<MakeDinner>(_serviceBusMessage.Body.ToString()).Should().Be(makeDinner);
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }
}
