using System.Collections.Concurrent;
using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqTelemetryFixture
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _eventQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _exchangeName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<string> _handled = new();
    private string _destinationName = string.Empty;
    private ServiceProvider? _serviceProvider;
    private ActivityTraceId _traceId;

    public void WhenNamingThePublishDestination(string exchangeName, string routingKey)
    {
        _destinationName = RabbitMqTelemetry.PublishDestination(exchangeName, routingKey);
    }

    public void WhenNamingTheProcessDestination(string exchangeName, string routingKey, string queueName)
    {
        _destinationName = RabbitMqTelemetry.ProcessDestination(exchangeName, routingKey, queueName);
    }

    public void ThenTheDestinationShouldBe(string expected)
    {
        _destinationName.ShouldBe(expected);
    }

    // Started outside any trace, as a host starts it, so the consumer doesn't run inside a span of the test's.
    public void GivenAStartedApplicationThatSendsAndPublishesWhatItReceives()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddRoute66(route66Options => route66Options.UseRabbitMq(_connectionString, rabbitMq =>
        {
            rabbitMq.Send<MakeDinner>().To(_queueName);
            rabbitMq.Receive<MakeDinner>().From(_queueName);
            rabbitMq.Publish<DinnerIsReady>().To(_exchangeName, "dinner.ready");
            rabbitMq.Receive<DinnerIsReady>().From(_eventQueueName);
        }).EnsureCreated());
        _serviceProvider = services.BuildServiceProvider();
        foreach (var hostedService in _serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public void WhenMakeDinnerIsSentAndDinnerIsReadyPublishedWithinATrace()
    {
        using (var testSpan = RecordedSpans.BeginTrace())
        {
            _traceId = testSpan.TraceId;
            var router = _serviceProvider!.GetRequiredService<IRoute66Router>();
            router.SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
            router.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
        }

        var waited = Stopwatch.StartNew();
        while (_handled.Count < 2 && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(20);
        }

        StopAndCleanUp();
    }

    public void ThenTheCommandsProcessSpanShouldBeTheChildOfItsPublishSpan()
    {
        var publish = Span($"publish {_queueName}");
        var process = Span($"process {_queueName}");

        publish.Kind.ShouldBe(ActivityKind.Producer);
        publish.GetTagItem("messaging.system").ShouldBe("rabbitmq");
        publish.GetTagItem("messaging.operation.name").ShouldBe("publish");
        publish.GetTagItem("messaging.destination.name").ShouldBe(_queueName);
        publish.GetTagItem("messaging.rabbitmq.destination.routing_key").ShouldBe(_queueName);
        process.Kind.ShouldBe(ActivityKind.Consumer);
        process.ParentSpanId.ShouldBe(publish.SpanId);
        process.GetTagItem("messaging.message.id").ShouldBe(publish.GetTagItem("messaging.message.id"));
        process.GetTagItem("messaging.rabbitmq.message.delivery_tag").ShouldNotBeNull();
        Span("handle MakeDinner").ParentSpanId.ShouldBe(process.SpanId);
    }

    public void ThenTheEventsSpansShouldBeNamedByExchangeRoutingKeyAndQueue()
    {
        var publish = Span($"publish {_exchangeName}:dinner.ready");
        var process = Span($"process {_exchangeName}:dinner.ready:{_eventQueueName}");

        process.ParentSpanId.ShouldBe(publish.SpanId);
        process.GetTagItem("messaging.rabbitmq.destination.routing_key").ShouldBe("dinner.ready");
    }

    private Activity Span(string name)
    {
        return RecordedSpans.In(_traceId).Where(span => span.DisplayName == name).ShouldHaveSingleItem();
    }

    private void StopAndCleanUp()
    {
        var serviceProvider = _serviceProvider!;
        foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var connection = new ConnectionFactory { Uri = new Uri(_connectionString) }.CreateConnectionAsync().GetAwaiter().GetResult();
        var channel = connection.CreateChannelAsync().GetAwaiter().GetResult();
        foreach (var queueName in new[] { _queueName, _eventQueueName })
        {
            channel.QueueDeleteAsync(queueName).GetAwaiter().GetResult();
            channel.QueueDeleteAsync(queueName + ".dead-letter").GetAwaiter().GetResult();
        }

        channel.ExchangeDeleteAsync(_exchangeName).GetAwaiter().GetResult();
        channel.CloseAsync().GetAwaiter().GetResult();
        connection.CloseAsync().GetAwaiter().GetResult();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ConcurrentQueue<string> _handled;

        public MakeDinnerHandler(ConcurrentQueue<string> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _handled.Enqueue(context.MessageId);
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        private readonly ConcurrentQueue<string> _handled;

        public DinnerIsReadyHandler(ConcurrentQueue<string> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handled.Enqueue(context.MessageId);
            return Task.CompletedTask;
        }
    }
}
