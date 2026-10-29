using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqBrokerFixture
{
    // Test queues expire a minute after their last use, so the tests leave nothing behind on the broker.
    private static readonly IDictionary<string, object?> ExpiringQueueArguments = new Dictionary<string, object?>
    {
        ["x-expires"] = 60_000
    };

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _exchangeName = $"route66-tests-{Guid.NewGuid():N}";
    private IConnection? _testConnection;
    private IChannel? _testChannel;
    private ServiceProvider? _serviceProvider;
    private MakeDinner? _makeDinner;
    private DinnerIsReady? _dinnerIsReady;
    private Func<Task>? _dispatchAction;

    public void GivenMakeDinnerIsSentToAQueueThatExists()
    {
        OpenTestChannel();
        DeclareQueue();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Send<MakeDinner>().To(_queueName));
    }

    public void GivenDinnerIsReadyIsPublishedToAnExchangeWithABoundQueue()
    {
        OpenTestChannel();
        DeclareQueue();
        _testChannel!.ExchangeDeclareAsync(_exchangeName, ExchangeType.Fanout, durable: false, autoDelete: true).GetAwaiter().GetResult();
        _testChannel.QueueBindAsync(_queueName, _exchangeName, string.Empty).GetAwaiter().GetResult();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Publish<DinnerIsReady>().To(_exchangeName));
    }

    public void GivenMakeDinnerIsSentToAQueueThatDoesNotExist()
    {
        OpenTestChannel();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Send<MakeDinner>().To(_queueName));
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

    public void ThenTheQueueShouldReceiveTheCommand()
    {
        var received = DispatchAndReceive();
        var makeDinner = _makeDinner!;

        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(received.Body.Span)).Should().Be(makeDinner);
        received.BasicProperties.CorrelationId.Should().Be(makeDinner.CorrelationId.ToString());
        received.BasicProperties.DeliveryMode.Should().Be(DeliveryModes.Persistent);
        MessageTypeHeaderOf(received).Should().EndWith("+MakeDinner, Late4dTrain.Route66.RabbitMq.Tests");
    }

    public void ThenTheBoundQueueShouldReceiveTheEvent()
    {
        var received = DispatchAndReceive();
        var dinnerIsReady = _dinnerIsReady!;

        JsonSerializer.Deserialize<DinnerIsReady>(Encoding.UTF8.GetString(received.Body.Span)).Should().Be(dinnerIsReady);
        received.BasicProperties.CorrelationId.Should().Be(dinnerIsReady.CorrelationId.ToString());
        MessageTypeHeaderOf(received).Should().EndWith("+DinnerIsReady, Late4dTrain.Route66.RabbitMq.Tests");
    }

    public void ThenSendingShouldFailBecauseNoQueueReceivedTheCommand()
    {
        _dispatchAction.Should().NotBeNull();

        _dispatchAction!
            .Should()
            .ThrowAsync<PublishException>()
            .GetAwaiter()
            .GetResult()
            .Which.IsReturn.Should().BeTrue();
    }

    public void ThenRoute66ShouldShutDownCleanly()
    {
        var shutDown = async () =>
        {
            await _serviceProvider!.DisposeAsync();
            await _testChannel!.CloseAsync();
            await _testConnection!.CloseAsync();
        };

        shutDown.Should().NotThrowAsync().GetAwaiter().GetResult();
    }

    private void OpenTestChannel()
    {
        var connectionFactory = new ConnectionFactory { Uri = new Uri(_connectionString) };
        _testConnection = connectionFactory.CreateConnectionAsync().GetAwaiter().GetResult();
        _testChannel = _testConnection.CreateChannelAsync().GetAwaiter().GetResult();
    }

    // Durable because RabbitMQ 4 rejects transient non-exclusive queues; x-expires still removes it.
    private void DeclareQueue()
    {
        _testChannel!
            .QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false, arguments: ExpiringQueueArguments)
            .GetAwaiter()
            .GetResult();
    }

    private void BuildRoute66(Action<Route66RabbitMqOptions> configureRoutes)
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(_connectionString, configureRoutes);
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    private BasicGetResult DispatchAndReceive()
    {
        _dispatchAction.Should().NotBeNull();
        _dispatchAction!.Should().NotThrowAsync().GetAwaiter().GetResult();

        // Publisher confirms mean the broker has routed the message by the time the dispatch completes.
        var received = _testChannel!.BasicGetAsync(_queueName, autoAck: true).GetAwaiter().GetResult();
        received.Should().NotBeNull();

        return received!;
    }

    private static string MessageTypeHeaderOf(BasicGetResult received)
    {
        received.BasicProperties.Headers.Should().ContainKey("Route66MessageType");

        return Encoding.UTF8.GetString((byte[])received.BasicProperties.Headers!["Route66MessageType"]!);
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
