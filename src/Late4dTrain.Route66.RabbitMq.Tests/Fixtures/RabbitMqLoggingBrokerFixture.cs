using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqLoggingBrokerFixture
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private ServiceProvider? _serviceProvider;
    private IReadOnlyList<FakeLogRecord> _logs = Array.Empty<FakeLogRecord>();

    public void GivenAnApplicationThatCreatesItsQueueAndSendsAndReceivesMakeDinner()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddFakeLogging());
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(route66Options => route66Options.UseRabbitMq(_connectionString, rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
        }).EnsureCreated());
        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenItStartsSendsMakeDinnerAndStopsOnceItIsHandled()
    {
        var serviceProvider = _serviceProvider!;
        try
        {
            foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
            {
                hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            serviceProvider.GetRequiredService<IRoute66Router>().SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
            var waited = Stopwatch.StartNew();
            while (!Logs(serviceProvider).Any(record => record.Message == "Making dinner.") && waited.Elapsed < WaitLimit)
            {
                Thread.Sleep(20);
            }

            foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
            {
                hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            _logs = Logs(serviceProvider);
        }
        finally
        {
            serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            DeleteQueues();
        }
    }

    public void ThenRoute66ShouldLogTheQueueTheReceivingTheSendAndTheHandling()
    {
        var sentId = _logs.Single(record => record.Id.Id == 4001).GetStructuredStateValue("MessageId");

        var route66Logs = _logs.Where(record => record.Id.Id is >= 1000 and < 6000).ToList();
        route66Logs.Select(record => (record.Id.Id, record.Id.Name, record.Level))
            .ShouldBe(new (int, string?, LogLevel)[]
            {
                (4020, "QueueCreated", LogLevel.Information),
                (4010, "ReceivingStarted", LogLevel.Information),
                (4001, "CommandSent", LogLevel.Debug),
                (1001, "HandlingMessage", LogLevel.Debug),
                (1002, "MessageHandled", LogLevel.Debug),
                (4011, "ReceivingStopped", LogLevel.Information)
            }, ignoreOrder: true);

        // The send's own log can come after its handling has begun: the broker may deliver the message to the consumer
        // before the publisher confirm reaches the sender. Everything else happens in this order.
        route66Logs.Select(record => record.Id.Id).Where(id => id != 4001).ShouldBe(new[] { 4020, 4010, 1001, 1002, 4011 });
        foreach (var record in _logs.Where(record => record.Id.Id is 1001 or 1002))
        {
            record.GetStructuredStateValue("MessageId").ShouldBe(sentId);
        }
        foreach (var record in _logs.Where(record => record.Id.Id is 4001 or 4010 or 4011 or 4020))
        {
            record.GetStructuredStateValue("QueueName").ShouldBe(_queueName);
        }
    }

    public void ThenTheHandlersLogShouldCarryTheReceivedMessagesId()
    {
        var sentId = _logs.Single(record => record.Id.Id == 4001).GetStructuredStateValue("MessageId");
        var handlerLog = _logs.Where(record => record.Message == "Making dinner.").ShouldHaveSingleItem();

        handlerLog.Scopes.OfType<IReadOnlyList<KeyValuePair<string, object?>>>().ShouldHaveSingleItem().ShouldContain(new KeyValuePair<string, object?>("MessageId", sentId));
    }

    private static IReadOnlyList<FakeLogRecord> Logs(IServiceProvider serviceProvider)
    {
        return serviceProvider.GetFakeLogCollector().GetSnapshot();
    }

    private void DeleteQueues()
    {
        var connection = new ConnectionFactory { Uri = new Uri(_connectionString) }.CreateConnectionAsync().GetAwaiter().GetResult();
        var channel = connection.CreateChannelAsync().GetAwaiter().GetResult();
        channel.QueueDeleteAsync(_queueName).GetAwaiter().GetResult();
        channel.QueueDeleteAsync(_queueName + ".dead-letter").GetAwaiter().GetResult();
        channel.CloseAsync().GetAwaiter().GetResult();
        connection.CloseAsync().GetAwaiter().GetResult();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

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
