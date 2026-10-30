using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqBrokerFixture
{
    private const string Source = "https://late4dtrain.com/route66-tests";

    // Test queues expire a minute after their last use, so the tests leave nothing behind on the broker.
    private static readonly IDictionary<string, object?> ExpiringQueueArguments = new Dictionary<string, object?>
    {
        ["x-expires"] = 60_000
    };

    // Delayed delivery needs a quorum queue; classic queues ignore the delivery time.
    private static readonly IDictionary<string, object?> ExpiringQuorumQueueArguments = new Dictionary<string, object?>
    {
        ["x-expires"] = 60_000,
        ["x-queue-type"] = "quorum"
    };

    private static readonly TimeSpan ScheduleDelay = TimeSpan.FromSeconds(2);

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
    private ScheduledMessage? _scheduled;

    public void GivenMakeDinnerIsSentToAQueueThatExists()
    {
        OpenTestChannel();
        DeclareQueue();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Send<MakeDinner>().To(_queueName));
    }

    public void GivenMakeDinnerIsSentToAQuorumQueueThatExists()
    {
        OpenTestChannel();
        _testChannel!
            .QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false, arguments: ExpiringQuorumQueueArguments)
            .GetAwaiter()
            .GetResult();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Send<MakeDinner>().To(_queueName));
    }

    public void GivenDinnerIsReadyIsPublishedToAnExchangeWithABoundQueue()
    {
        OpenTestChannel();
        DeclareQueue();
        DeclareExchangeBoundToTheQueue();
        BuildRoute66(rabbitMqOptions => rabbitMqOptions.Publish<DinnerIsReady>().To(_exchangeName));
    }

    public void GivenAnInProcessMakeDinnerHandlerPublishesDinnerIsReadyToAnExchangeWithABoundQueue()
    {
        OpenTestChannel();
        DeclareQueue();
        DeclareExchangeBoundToTheQueue();

        var services = new ServiceCollection();
        services.AddSingleton<HandledMessageRecorder>();
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri(Source);
            route66Options.UseInProcess(inProcessOptions => inProcessOptions.RegisterHandlersFor<MakeDinner>());
            route66Options.UseRabbitMq(_connectionString, rabbitMqOptions => rabbitMqOptions.Publish<DinnerIsReady>().To(_exchangeName));
        });

        _serviceProvider = services.BuildServiceProvider();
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

    public void WhenSchedulingMakeDinnerInTwoSeconds()
    {
        _makeDinner = new MakeDinner(Guid.NewGuid());
        var commandRouter = _serviceProvider!.GetRequiredService<ICommandRouter>();
        _dispatchAction = async () => _scheduled = await commandRouter.ScheduleSendAsync(_makeDinner, ScheduleDelay);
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
        received.BasicProperties.DeliveryMode.Should().Be(DeliveryModes.Persistent);
        ThenItShouldBeACloudEventStartingItsOwnConversation(received, "com.late4dtrain.dinner.make.v1");
        received.BasicProperties.Headers.Should().NotContainKey("cloudEvents_causationid");
    }

    public void ThenTheBoundQueueShouldReceiveTheEvent()
    {
        var received = DispatchAndReceive();
        var dinnerIsReady = _dinnerIsReady!;

        JsonSerializer.Deserialize<DinnerIsReady>(Encoding.UTF8.GetString(received.Body.Span)).Should().Be(dinnerIsReady);
        ThenItShouldBeACloudEventStartingItsOwnConversation(received, typeof(DinnerIsReady).FullName!);
    }

    public void ThenTheBoundQueueShouldReceiveTheEventInTheCommandsConversation()
    {
        var received = DispatchAndReceive();
        var makeDinner = _makeDinner!;
        var handledCommand = _serviceProvider!.GetRequiredService<HandledMessageRecorder>();

        JsonSerializer.Deserialize<DinnerIsReady>(Encoding.UTF8.GetString(received.Body.Span))!.DinnerId.Should().Be(makeDinner.DinnerId);
        handledCommand.MessageId.Should().NotBeNullOrEmpty();
        ThenItShouldBeACloudEvent(received, typeof(DinnerIsReady).FullName!, handledCommand.CorrelationId!);
        HeaderOf(received, "cloudEvents_causationid").Should().Be(handledCommand.MessageId);
    }

    public void ThenTheQueueShouldReceiveTheCommandOnlyOnceTheDelayHasPassed()
    {
        var sinceScheduling = Stopwatch.StartNew();
        var received = DispatchAndReceive(waitUpTo: TimeSpan.FromSeconds(15));
        var makeDinner = _makeDinner!;

        // The router takes the delay from just before the send, so allow for the time the send itself took.
        sinceScheduling.Elapsed.Should().BeGreaterThan(ScheduleDelay - TimeSpan.FromMilliseconds(250));
        JsonSerializer.Deserialize<MakeDinner>(Encoding.UTF8.GetString(received.Body.Span)).Should().Be(makeDinner);
        received.BasicProperties.Headers.Should().ContainKey("x-opt-delivery-time").WhoseValue.Should().BeOfType<long>();
        _scheduled!.Id.Should().Be(received.BasicProperties.MessageId);
        ThenItShouldBeACloudEventStartingItsOwnConversation(received, "com.late4dtrain.dinner.make.v1");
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

    private void DeclareExchangeBoundToTheQueue()
    {
        _testChannel!.ExchangeDeclareAsync(_exchangeName, ExchangeType.Fanout, durable: false, autoDelete: true).GetAwaiter().GetResult();
        _testChannel.QueueBindAsync(_queueName, _exchangeName, string.Empty).GetAwaiter().GetResult();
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
            route66Options.Source = new Uri(Source);
            route66Options.UseRabbitMq(_connectionString, configureRoutes);
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    // Publisher confirms mean the broker has routed the message by the time the dispatch completes, so an undelayed
    // message is there straight away. A delayed one is polled for, up to waitUpTo.
    private BasicGetResult DispatchAndReceive(TimeSpan? waitUpTo = null)
    {
        _dispatchAction.Should().NotBeNull();
        _dispatchAction!.Should().NotThrowAsync().GetAwaiter().GetResult();

        var waited = Stopwatch.StartNew();
        var received = _testChannel!.BasicGetAsync(_queueName, autoAck: true).GetAwaiter().GetResult();
        while (received is null && waited.Elapsed < (waitUpTo ?? TimeSpan.Zero))
        {
            Thread.Sleep(50);
            received = _testChannel.BasicGetAsync(_queueName, autoAck: true).GetAwaiter().GetResult();
        }

        received.Should().NotBeNull();

        return received!;
    }

    // Sent outside any handler, so its correlation id is its own id.
    private static void ThenItShouldBeACloudEventStartingItsOwnConversation(BasicGetResult received, string type)
    {
        ThenItShouldBeACloudEvent(received, type, received.BasicProperties.MessageId!);
    }

    private static void ThenItShouldBeACloudEvent(BasicGetResult received, string type, string correlationId)
    {
        var properties = received.BasicProperties;

        HeaderOf(received, "cloudEvents_specversion").Should().Be("1.0");
        HeaderOf(received, "cloudEvents_id").Should().Be(properties.MessageId).And.NotBeNullOrEmpty();
        HeaderOf(received, "cloudEvents_source").Should().Be(Source);
        HeaderOf(received, "cloudEvents_type").Should().Be(type);
        DateTimeOffset.Parse(HeaderOf(received, "cloudEvents_time")).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        HeaderOf(received, "cloudEvents_correlationid").Should().Be(correlationId);
        properties.CorrelationId.Should().Be(correlationId);
        properties.Type.Should().Be(type);
        properties.ContentType.Should().Be("application/json");
    }

    // RabbitMQ delivers string header values as UTF-8 bytes.
    private static string HeaderOf(BasicGetResult received, string name)
    {
        received.BasicProperties.Headers.Should().ContainKey(name);

        return Encoding.UTF8.GetString((byte[])received.BasicProperties.Headers![name]!);
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class HandledMessageRecorder
    {
        public string? MessageId { get; set; }
        public string? CorrelationId { get; set; }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly IEventRouter _eventRouter;
        private readonly HandledMessageRecorder _recorder;

        public MakeDinnerHandler(IEventRouter eventRouter, HandledMessageRecorder recorder)
        {
            _eventRouter = eventRouter;
            _recorder = recorder;
        }

        // Publishes through the injected router, not the context: the conversation still carries on to RabbitMQ.
        public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _recorder.MessageId = context.MessageId;
            _recorder.CorrelationId = context.CorrelationId;

            await _eventRouter.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
        }
    }
}
