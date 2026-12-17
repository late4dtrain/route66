using System.Collections.Concurrent;
using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqReceiveBrokerFixture
{
    private const int DeliveryLimit = 2;
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _eventQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _deadLetterQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _exchangeName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly Handled _handled = new();
    private IConnection? _testConnection;
    private IChannel? _testChannel;
    private ServiceProvider? _serviceProvider;
    private ReceiverSnapshot? _initialSubscription;
    private readonly Stopwatch _loss = new();
    public TimeSpan DetectionTime { get; private set; }
    public TimeSpan RecoveryTime { get; private set; }
    private int? _localRetries;

    public void GivenAnApplicationThatSendsAndReceivesMakeDinnerThroughAQueue()
    {
        OpenTestChannel();
        DeclareQueue(_queueName);
        StartApplication(rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
        });
        var probe = _serviceProvider!.GetRequiredService<IReceiverProbe>();
        _initialSubscription = probe.Snapshot;
        _initialSubscription.State.ShouldBe(ReceiverState.Active);
        probe.ActiveCallbacks.ShouldBe(0);
    }

    public void GivenAMakeDinnerHandlerThatPublishesDinnerIsReadyToAnExchangeThisApplicationAlsoReceivesFrom()
    {
        OpenTestChannel();
        DeclareQueue(_queueName);
        DeclareQueue(_eventQueueName);
        _testChannel!.ExchangeDeclareAsync(_exchangeName, ExchangeType.Fanout, durable: false, autoDelete: true).GetAwaiter().GetResult();
        _testChannel.QueueBindAsync(_eventQueueName, _exchangeName, string.Empty).GetAwaiter().GetResult();
        _handled.PublishDinnerIsReady = true;
        StartApplication(rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
            rabbitMq.Publish<DinnerIsReady>().To(_exchangeName);
            rabbitMq.Receive<DinnerIsReady>().From(_eventQueueName);
        });
    }

    public void GivenAMakeDinnerHandlerThatFailsTheFirstTime()
    {
        _handled.FailuresToGo = 1;
        GivenAnApplicationThatSendsAndReceivesMakeDinnerThroughAQueue();
    }

    public void GivenAMakeDinnerQueueWithDeadLetterRouting()
    {
        OpenTestChannel();
        DeclareQueue(_deadLetterQueueName);
        DeclareQueue(_queueName, new Dictionary<string, object?>
        {
            ["x-delivery-limit"] = DeliveryLimit,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = _deadLetterQueueName
        });
        StartApplication(rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
        });
    }

    public void GivenAFailingHandlerAndAQuorumQueueWithASmallDeliveryLimit()
    {
        // Bound the number of failures even if a regression causes the broker to retry indefinitely.
        _handled.FailuresToGo = DeliveryLimit + 1;
        GivenAMakeDinnerQueueWithDeadLetterRouting();
    }

    public void GivenAFailingHandlerWithOneLocalRetryBeforeDeadLettering()
    {
        // Exhaust local retries before the quorum queue's own delivery limit could take effect.
        _localRetries = 1;
        GivenAFailingHandlerAndAQuorumQueueWithASmallDeliveryLimit();
    }

    public void GivenAQueueWithADeadLetterQueueThatOnlyMakeDinnerIsReceivedFrom()
    {
        OpenTestChannel();
        DeclareQueue(_deadLetterQueueName);
        DeclareQueue(_queueName, new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = _deadLetterQueueName
        });
        StartApplication(rabbitMq => rabbitMq.Receive<MakeDinner>().From(_queueName));
    }

    public void WhenSendingMakeDinner()
    {
        Router.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenTheBrokerCancelsTheConsumerByRemovingItsQueue()
    {
        _loss.Restart();
        _testChannel!.QueueDeleteAsync(_queueName, ifUnused: false, ifEmpty: false).GetAwaiter().GetResult();
        DeclareQueue(_queueName);
    }

    public async Task WhenTheReceivingConnectionCloses()
    {
        // Clear just this application's lazy receiving connection. Closing the real AMQP
        // connection shuts down its channel without deleting the queue or stopping the loop.
        var connections = _serviceProvider!.GetRequiredService<RabbitMqConnectionCache>();
        _loss.Restart();
        var receiver = connections.GetReceivingConnection(new Route66RabbitMqOptions { ConnectionString = _connectionString });
        await receiver.CloseConnectionAsync();
    }

    public void ThenOneConsumerShouldReturnAndProcessAProbe()
    {
        var loop = _serviceProvider!.GetRequiredService<RabbitMqReceiveLoop>();
        var probe = _serviceProvider!.GetRequiredService<IReceiverProbe>();
        try
        {
            WaitUntil(() => probe.Snapshot.State == ReceiverState.Recovering);
            DetectionTime = _loss.Elapsed;
            probe.Snapshot.State.ShouldBe(ReceiverState.Recovering);
            probe.Snapshot.Cause.ShouldBeOneOf(ReceiverCause.ConsumerCancelled, ReceiverCause.ChannelShutdown);
            WaitUntil(() => probe.Snapshot.State == ReceiverState.Active &&
                _testChannel!.ConsumerCountAsync(_queueName).GetAwaiter().GetResult() == 1);
            RecoveryTime = _loss.Elapsed - DetectionTime;
            probe.Snapshot.ShouldBeSameAs(loop.Snapshot);
            loop.Snapshot.ShouldNotBeSameAs(_initialSubscription);
            loop.Snapshot.State.ShouldBe(ReceiverState.Active);
            _testChannel!.ConsumerCountAsync(_queueName).GetAwaiter().GetResult().ShouldBe(1u);
            WhenSendingMakeDinner();
        }
        catch
        {
            StopApplication();
            CloseTestChannel();
            throw;
        }
    }

    public void WhenSendingMakeDinnerThatItsHandlerMustRejectPermanently()
    {
        Router.SendAsync(new MakeDinner(Guid.NewGuid(), Reject: true)).GetAwaiter().GetResult();
    }

    public void WhenSendingMakeDinnerInAConversationBegunAtAnEntryPoint()
    {
        using (MessageScope.BeginConversation("conversation-from-request"))
        {
            WhenSendingMakeDinner();
        }
    }

    public void WhenACloudEventOfAnotherTypeIsPublishedToTheQueue()
    {
        var properties = new BasicProperties
        {
            MessageId = "unknown-message",
            ContentType = "application/json",
            Headers = new Dictionary<string, object?>
            {
                ["cloudEvents_specversion"] = "1.0",
                ["cloudEvents_id"] = "unknown-message",
                ["cloudEvents_type"] = "com.late4dtrain.unknown"
            }
        };

        _testChannel!.BasicPublishAsync(string.Empty, _queueName, false, properties, "{}"u8.ToArray()).GetAwaiter().GetResult();
    }

    public void ThenItsHandlerShouldRunInANewConversation()
    {
        WaitUntil(() => _handled.Commands.Count >= 1);

        var command = _handled.Commands.ShouldHaveSingleItem();
        command.CorrelationId.ShouldBe(command.MessageId);
        command.CausationId.ShouldBeNull();
    }

    public void ThenTheQueueShouldBeEmptyOnceReceivingStops()
    {
        StopApplication();

        _testChannel!.BasicGetAsync(_queueName, autoAck: true).GetAwaiter().GetResult().ShouldBeNull();
        CloseTestChannel();
    }

    public void ThenTheEventShouldArriveInTheSameConversationCausedByTheCommand()
    {
        WaitUntil(() => _handled.Events.Count >= 1);
        StopApplication();
        CloseTestChannel();

        var command = _handled.Commands.ShouldHaveSingleItem();
        var @event = _handled.Events.ShouldHaveSingleItem();
        command.CorrelationId.ShouldBe("conversation-from-request");
        @event.CorrelationId.ShouldBe("conversation-from-request");
        @event.CausationId.ShouldBe(command.MessageId);
    }

    public void ThenItShouldBeHandledOnTheSecondDelivery()
    {
        WaitUntil(() => _handled.Commands.Count >= 1);
        StopApplication();
        CloseTestChannel();

        _handled.Attempts.ShouldBe(2);
        _handled.Commands.ShouldHaveSingleItem();
    }

    public void ThenItShouldEndUpInTheDeadLetterQueueUnhandled()
    {
        WaitForDeadLetter().BasicProperties.MessageId.ShouldBe("unknown-message");
        _handled.Attempts.ShouldBe(0);
    }

    public void ThenItShouldEndUpInTheDeadLetterQueueAfterOneDelivery()
    {
        WaitForDeadLetter();
        _handled.Attempts.ShouldBe(1);
    }

    public void ThenItShouldBeDeadLetteredAfterTheAllowedRetries()
    {
        ThenItShouldBeDeadLetteredAfterAttempts(DeliveryLimit + 1);
    }

    public void ThenItShouldBeDeadLetteredAfterAttempts(int attempts)
    {
        WaitForDeadLetter();
        _handled.Attempts.ShouldBe(attempts);
        _handled.Commands.ShouldBeEmpty();
    }

    private BasicGetResult WaitForDeadLetter()
    {
        BasicGetResult? deadLettered = null;
        using var timeout = new CancellationTokenSource(WaitLimit);
        try
        {
            while (deadLettered is null && _handled.Commands.IsEmpty && !timeout.IsCancellationRequested)
            {
                Thread.Sleep(50);
                deadLettered = _testChannel!.BasicGetAsync(_deadLetterQueueName, autoAck: true, cancellationToken: timeout.Token)
                    .GetAwaiter().GetResult();
            }
        }
        finally
        {
            StopApplication();
            CloseTestChannel();
        }

        deadLettered.ShouldNotBeNull();
        return deadLettered!;
    }

    private IRoute66Router Router => _serviceProvider!.GetRequiredService<IRoute66Router>();

    private void StartApplication(Action<Route66RabbitMqOptions> configureRabbitMq)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddRoute66(routes =>
        {
            if (_localRetries is { } retries)
            {
                routes.UseRecoverability<MakeDinner>(options =>
                {
                    options.MaxRetries = retries;
                    options.InitialDelay = TimeSpan.Zero;
                });
            }

            routes.UseRabbitMq(_connectionString, configureRabbitMq);
        });

        _serviceProvider = services.BuildServiceProvider();
        foreach (var hostedService in _serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    private void StopApplication()
    {
        var serviceProvider = _serviceProvider!;
        foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void OpenTestChannel()
    {
        var connectionFactory = new ConnectionFactory { Uri = new Uri(_connectionString) };
        _testConnection = connectionFactory.CreateConnectionAsync().GetAwaiter().GetResult();
        _testChannel = _testConnection.CreateChannelAsync().GetAwaiter().GetResult();
    }

    private void CloseTestChannel()
    {
        _testChannel!.CloseAsync().GetAwaiter().GetResult();
        _testConnection!.CloseAsync().GetAwaiter().GetResult();
    }

    // Quorum queues, which expire a minute after their last use.
    private void DeclareQueue(string queueName, IDictionary<string, object?>? extraArguments = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["x-expires"] = 60_000,
            ["x-queue-type"] = "quorum"
        };
        foreach (var argument in extraArguments ?? new Dictionary<string, object?>())
        {
            arguments[argument.Key] = argument.Value;
        }

        _testChannel!.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, arguments: arguments).GetAwaiter().GetResult();
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(20);
        }
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId, bool Reject = false) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record HandledMessage(string MessageId, string CorrelationId, string? CausationId);

    public sealed class Handled
    {
        private int _attempts;

        public ConcurrentQueue<HandledMessage> Commands { get; } = new();
        public ConcurrentQueue<HandledMessage> Events { get; } = new();
        public int FailuresToGo { get; set; }
        public bool PublishDinnerIsReady { get; set; }
        public int Attempts => _attempts;

        public bool ShouldFail()
        {
            return Interlocked.Increment(ref _attempts) <= FailuresToGo;
        }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly Handled _handled;

        public MakeDinnerHandler(Handled handled)
        {
            _handled = handled;
        }

        public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            var shouldFail = _handled.ShouldFail();
            if (context.Message.Reject)
            {
                throw new DeadLetterMessageException("This dinner cannot be cooked.");
            }

            if (shouldFail)
            {
                throw new InvalidOperationException("The oven isn't hot yet.");
            }

            _handled.Commands.Enqueue(new HandledMessage(context.MessageId, context.CorrelationId, context.CausationId));
            if (_handled.PublishDinnerIsReady)
            {
                await context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
            }
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        private readonly Handled _handled;

        public DinnerIsReadyHandler(Handled handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handled.Events.Enqueue(new HandledMessage(context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }
}
