using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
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
    private Func<Task>? _dispatchAction;
    private BasicProperties? _properties;
    private ReadOnlyMemory<byte> _body;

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

    public void WhenCreatingTheRabbitMqMessage()
    {
        var makeDinner = _makeDinner!;
        _properties = RabbitMqMessageFactory.CreateProperties(makeDinner);
        _body = RabbitMqMessageFactory
            .CreateBodyAsync(makeDinner, new SystemTextJsonMessageSerializer(), CancellationToken.None)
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
        _properties.Should().NotBeNull();
        var properties = _properties!;
        var makeDinner = _makeDinner!;

        properties.CorrelationId.Should().Be(makeDinner.CorrelationId.ToString());
        properties.Persistent.Should().BeTrue();
        properties.Headers.Should().ContainKey("Route66MessageType")
            .WhoseValue.Should().Be("Late4dTrain.Route66.RabbitMq.Tests.Fixtures.RabbitMqTransportFixture+MakeDinner, Late4dTrain.Route66.RabbitMq.Tests");
        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(_body.Span)).Should().Be(makeDinner);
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
