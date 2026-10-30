using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqEntityCreationBrokerFixture
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _eventQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _exchangeName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly Handled _handled = new();
    private readonly RecordingLoggerFactory _logs = new();
    private readonly List<ServiceProvider> _applications = new();
    private IConnection? _testConnection;

    public void GivenAnApplicationThatSendsAndReceivesMakeDinnerAndPublishesAndReceivesDinnerIsReady()
    {
        AddApplication(rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
            rabbitMq.Publish<DinnerIsReady>().To(_exchangeName, "dinner.ready");
            rabbitMq.Receive<DinnerIsReady>().From(_eventQueueName);
        });
    }

    public void GivenAnApplicationThatReceivesDinnerIsReadyFromAQueueBoundToAnotherApplicationsExchange()
    {
        AddApplication(rabbitMq => rabbitMq.Receive<DinnerIsReady>().From(_eventQueueName).BoundTo(_exchangeName, "dinner.*"));
    }

    public void GivenAnApplicationThatReceivesMakeDinner()
    {
        AddApplication(rabbitMq => rabbitMq.Receive<MakeDinner>().From(_queueName));
    }

    public void GivenAnApplicationThatReceivesDinnerIsReadyWithoutSayingWhereFrom()
    {
        AddApplication(rabbitMq => rabbitMq.Receive<DinnerIsReady>().From(_eventQueueName));
    }

    public void GivenAClassicQueueAndAFanoutExchangeWithTheSameNamesAlreadyExist()
    {
        var channel = OpenTestChannel();
        channel.QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false).GetAwaiter().GetResult();
        channel.QueueDeclareAsync(_eventQueueName, durable: true, exclusive: false, autoDelete: false).GetAwaiter().GetResult();
        channel.ExchangeDeclareAsync(_exchangeName, ExchangeType.Fanout, durable: true).GetAwaiter().GetResult();
        channel.CloseAsync().GetAwaiter().GetResult();
    }

    public void WhenTheApplicationStarts()
    {
        foreach (var hostedService in _applications[0].GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public void WhenItSendsMakeDinnerAndPublishesDinnerIsReady()
    {
        var router = _applications[0].GetRequiredService<IRouter>();
        router.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
        router.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenAnotherApplicationPublishesDinnerIsReadyWithRoutingKeyDinnerReady()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66Options =>
            route66Options.UseRabbitMq(_connectionString, rabbitMq => rabbitMq.Publish<DinnerIsReady>().To(_exchangeName, "dinner.ready")));
        var publisher = services.BuildServiceProvider();
        _applications.Add(publisher);

        publisher.GetRequiredService<IEventRouter>().PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenAMessageItCanNeverHandleArrives()
    {
        var channel = OpenTestChannel();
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

        channel.BasicPublishAsync(string.Empty, _queueName, false, properties, "{}"u8.ToArray()).GetAwaiter().GetResult();
        channel.CloseAsync().GetAwaiter().GetResult();
    }

    public void ThenTheCommandAndTheEventShouldBeHandled()
    {
        WithCleanUp(() =>
        {
            WaitUntil(() => _handled.Commands.Count >= 1 && _handled.Events.Count >= 1);

            _handled.Commands.Should().ContainSingle();
            _handled.Events.Should().ContainSingle();
        }, onlyOnFailure: true);
    }

    public void ThenTheQueuesShouldBeQuorumQueuesThatDeadLetterToTheirOwnDeadLetterQueues()
    {
        WithCleanUp(() =>
        {
            foreach (var queueName in new[] { _queueName, _eventQueueName })
            {
                var deadLetterQueueName = queueName + ".dead-letter";

                // Declaring an existing queue with different arguments fails, so these succeed only if the arguments match.
                Redeclare(channel => channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object?>
                    {
                        ["x-queue-type"] = "quorum",
                        ["x-dead-letter-exchange"] = string.Empty,
                        ["x-dead-letter-routing-key"] = deadLetterQueueName
                    })).Should().BeTrue($"{queueName} should be a quorum queue dead-lettering to {deadLetterQueueName}");
                Redeclare(channel => channel.QueueDeclareAsync(deadLetterQueueName, durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" })).Should().BeTrue();
            }
        }, onlyOnFailure: true);
    }

    public void ThenTheExchangeShouldBeADurableTopicExchange()
    {
        WithCleanUp(() =>
            Redeclare(channel => channel.ExchangeDeclareAsync(_exchangeName, ExchangeType.Topic, durable: true)).Should().BeTrue());
    }

    public void ThenTheEventShouldBeHandled()
    {
        WithCleanUp(() =>
        {
            WaitUntil(() => _handled.Events.Count >= 1);

            _handled.Events.Should().ContainSingle();
        });
    }

    public void ThenItShouldEndUpInTheDeadLetterQueueEnsureCreatedMade()
    {
        WithCleanUp(() =>
        {
            var channel = OpenTestChannel();
            BasicGetResult? deadLettered = null;
            var waited = Stopwatch.StartNew();
            while (deadLettered is null && waited.Elapsed < WaitLimit)
            {
                Thread.Sleep(50);
                deadLettered = channel.BasicGetAsync(_queueName + ".dead-letter", autoAck: true).GetAwaiter().GetResult();
            }

            channel.CloseAsync().GetAwaiter().GetResult();
            deadLettered.Should().NotBeNull();
            deadLettered!.BasicProperties.MessageId.Should().Be("unknown-message");
        });
    }

    public void ThenTheExistingQueueAndExchangeShouldBeLeftAsTheyWere()
    {
        WithCleanUp(() =>
        {
            Redeclare(channel => channel.QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false)).Should().BeTrue();
            Redeclare(channel => channel.ExchangeDeclareAsync(_exchangeName, ExchangeType.Fanout, durable: true)).Should().BeTrue();
            Redeclare(channel => channel.QueueDeclarePassiveAsync(_queueName + ".dead-letter")).Should().BeFalse();
        });
    }

    public void ThenItShouldWarnThatTheQueueIsntBoundToAnyExchange()
    {
        WithCleanUp(() => _logs.Warnings.Should().ContainSingle()
            .Which.Should().Contain(_eventQueueName).And.Contain("isn't bound to any exchange"));
    }

    private void AddApplication(Action<Route66RabbitMqOptions> configureRabbitMq)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(_logs);
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddRoute66(route66Options => route66Options.UseRabbitMq(_connectionString, configureRabbitMq).EnsureCreated());

        _applications.Add(services.BuildServiceProvider());
    }

    // Whether the declaration succeeds against what the broker already has.
    private bool Redeclare(Func<IChannel, Task> declare)
    {
        var channel = OpenTestChannel();
        try
        {
            declare(channel).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationInterruptedException)
        {
            return false;
        }
        finally
        {
            channel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private IChannel OpenTestChannel()
    {
        _testConnection ??= new ConnectionFactory { Uri = new Uri(_connectionString) }.CreateConnectionAsync().GetAwaiter().GetResult();
        return _testConnection.CreateChannelAsync().GetAwaiter().GetResult();
    }

    private void WithCleanUp(Action assert, bool onlyOnFailure = false)
    {
        try
        {
            assert();
        }
        catch
        {
            CleanUp();
            throw;
        }

        if (!onlyOnFailure)
        {
            CleanUp();
        }
    }

    // Stops the applications and deletes everything the test or EnsureCreated declared.
    private void CleanUp()
    {
        foreach (var application in _applications)
        {
            foreach (var hostedService in application.GetServices<IHostedService>())
            {
                hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            application.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _applications.Clear();
        var channel = OpenTestChannel();
        foreach (var queueName in new[] { _queueName, _eventQueueName })
        {
            channel.QueueDeleteAsync(queueName).GetAwaiter().GetResult();
            channel.QueueDeleteAsync(queueName + ".dead-letter").GetAwaiter().GetResult();
        }

        channel.ExchangeDeleteAsync(_exchangeName).GetAwaiter().GetResult();
        channel.CloseAsync().GetAwaiter().GetResult();
        _testConnection!.CloseAsync().GetAwaiter().GetResult();
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(20);
        }
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class Handled
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly Handled _handled;

        public MakeDinnerHandler(Handled handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _handled.Commands.Enqueue(context.MessageId);
            return Task.CompletedTask;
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
            _handled.Events.Enqueue(context.MessageId);
            return Task.CompletedTask;
        }
    }

    // Keeps the warnings Route66 logs, formatted.
    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }
    }
}
