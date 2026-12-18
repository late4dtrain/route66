using System.Reflection;
using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqReceiveFixture
{
    public void GivenMetrics(Diagnostics.Route66Metrics metrics) => _services.AddSingleton(metrics);

    internal static string ReceiverSettings => ConnectionString;

    // Well-formed but unreachable. Receive loops only connect when started, which these tests don't do.
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private MessageEnvelope? _sent;
    private BasicProperties? _sentProperties;
    private MessageEnvelope? _read;
    private Action? _registerAction;
    private FailingHandler? _failingHandler;
    private SettlementChannel? _channel;

    public void GivenAMessageSentFromInsideAnotherHandler()
    {
        using (MessageScope.BeginHandling(new MessageMetadata("senders-message-id", "senders-conversation", null)))
        {
            _sent = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
                .CreateAsync(new MakeDinner(Guid.NewGuid()), new SystemTextJsonMessageSerializer())
                .GetAwaiter()
                .GetResult();
        }

        _sentProperties = RabbitMqMessageFactory.CreateProperties(_sent);
    }

    public void GivenReceiveRoutesForTwoQueues()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMq =>
            {
                rabbitMq.Receive<MakeDinner>().From("make-dinner");
                rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");
            });
        });
    }

    public void WhenBuildingTheServiceProvider()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    // RabbitMQ hands string headers back as UTF-8 bytes.
    public void WhenReadingItAsTheBrokerDeliversIt()
    {
        var delivered = new BasicProperties
        {
            MessageId = _sentProperties!.MessageId,
            ContentType = _sentProperties.ContentType,
            Headers = _sentProperties.Headers!.ToDictionary(
                header => header.Key,
                header => header.Value is string text ? (object?)Encoding.UTF8.GetBytes(text) : header.Value)
        };

        _read = RabbitMqMessageReader.TryRead(delivered, _sent!.Data, out _);
    }

    public void WhenReceivingACommandThatHasNoHandler()
    {
        _registerAction = () => new ServiceCollection().AddRoute66(route66Options =>
        {
            route66Options.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
        });
    }

    public Task WhenDeliveringItToAFailingHandler(bool permanent)
    {
        return DeliverAsync(new FailingHandler(permanent, int.MaxValue));
    }

    public Task WhenDeliveringWithRetriesAsync(int failures, bool permanent = false, RetryExhaustionAction onExhaustion = RetryExhaustionAction.DeadLetter)
    {
        return DeliverAsync(new FailingHandler(permanent, failures), routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 2;
            options.InitialDelay = TimeSpan.Zero;
            options.OnExhaustion = onExhaustion;
        }));
    }

    private async Task DeliverAsync(FailingHandler handler, Action<Route66Builder>? configure = null)
    {
        _failingHandler = handler;
        _services.AddSingleton<ICommandHandler<MakeDinner>>(handler);
        _services.AddRoute66(routes =>
        {
            configure?.Invoke(routes);
            routes.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<MakeDinner>().From("make-dinner"));
        });
        await using var provider = _services.BuildServiceProvider();
        var channel = DispatchProxy.Create<IChannel, SettlementChannel>();
        _channel = (SettlementChannel)channel;
        var delivery = new BasicDeliverEventArgs("consumer", 42, false, string.Empty, "make-dinner", _sentProperties!, _sent!.Data, CancellationToken.None);

        await provider.GetRequiredService<RabbitMqReceiveLoop>().HandleAsync(channel, delivery);
    }

    public void ThenEachAttemptShouldHaveTheIncomingId(int attempts)
    {
        _failingHandler!.MessageIds.ShouldBe(Enumerable.Repeat(_sent!.Id, attempts));
    }

    public void ThenTheDeliveryShouldBeAcknowledged()
    {
        _channel!.Acknowledgements.ShouldHaveSingleItem().ShouldBe((42UL, false));
        _channel.Rejections.ShouldBeEmpty();
    }

    public void ThenTheDeliveryShouldBeRejected(bool requeue)
    {
        _channel!.Acknowledgements.ShouldBeEmpty();
        _channel!.Rejections.ShouldHaveSingleItem().ShouldBe((42UL, requeue));
    }

    public async Task DeliverQueryWithBrokenReplyConnectionAsync(bool permanent)
    {
        var handler = new DinnerQueryHandler();
        _services.AddSingleton<IQueryHandler<GetDinner, string>>(handler);
        _services.AddRoute66(_ => { });
        await using var provider = _services.BuildServiceProvider();
        var serializer = new SystemTextJsonMessageSerializer();
        var query = await new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(new GetDinner(permanent), serializer);
        var properties = RabbitMqMessageFactory.CreateQueryProperties(query, TimeSpan.FromSeconds(10));
        properties.ReplyTo = "amq.rabbitmq.reply-to.test";
        var delivery = new BasicDeliverEventArgs("consumer", 42, false, string.Empty, "queries", properties, query.Data, CancellationToken.None);
        var channel = DispatchProxy.Create<IChannel, SettlementChannel>();
        var factory = DispatchProxy.Create<IConnectionFactory, UnavailableBroker>();
        await using var connection = new RabbitMqConnection(factory);
        var logger = new FakeLogger();
        var processor = new ReceivedMessageProcessor(new Dictionary<string, Type> { [query.Type] = typeof(GetDinner) },
            serializer, provider.GetRequiredService<HandlerRunner>());
        await using var loop = new RabbitMqReceiveLoop(connection, "queries", 1, processor, logger);

        await loop.HandleAsync(channel, delivery);

        handler.Calls.ShouldBe(1);
        ((SettlementChannel)channel).Rejections.ShouldHaveSingleItem().ShouldBe((42UL, !permanent));
        ((SettlementChannel)channel).Acknowledgements.ShouldBeEmpty();
        var logged = logger.Collector.GetSnapshot().Where(log => log.Id.Id == (permanent ? 4016 : 4012)).ShouldHaveSingleItem();
        logged.Exception.ShouldBeSameAs(((UnavailableBroker)factory).Failure);
        logged.GetStructuredStateValue("MessageId").ShouldBe(query.Id);
    }

    public void ThenTheEnvelopeShouldMatchTheOneThatWasSent()
    {
        _read.ShouldNotBeNull();
        var read = _read!;
        var sent = _sent!;

        read.Id.ShouldBe(sent.Id);
        read.Source.ShouldBe(sent.Source);
        read.Type.ShouldBe("com.late4dtrain.dinner.make.v1");
        read.Time.ShouldBe(sent.Time);
        read.DataContentType.ShouldBe(sent.DataContentType);
        read.CorrelationId.ShouldBe("senders-conversation");
        read.CausationId.ShouldBe("senders-message-id");
        read.Data.ToArray().ShouldBe(sent.Data.ToArray());
    }

    public void ThenThereShouldBeTwoReceiveLoopsAndOneHostedService()
    {
        var serviceProvider = _serviceProvider!;

        serviceProvider.GetServices<RabbitMqReceiveLoop>().Count().ShouldBe(2);
        serviceProvider.GetServices<IHostedService>().ShouldHaveSingleItem();
    }

    public void ThenRegistrationShouldFailBecauseTheCommandHasNoHandler()
    {
        _registerAction.ShouldNotBeNull();

        _registerAction!.ShouldThrow<InvalidOperationException>().Message.ShouldBe($"No command handler registered for command type {typeof(MakeDinner).FullName}");
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record GetDinner(bool Reject) : IQuery<string>;

    private sealed class DinnerQueryHandler : IQueryHandler<GetDinner, string>
    {
        public int Calls { get; private set; }

        public Task<string> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return context.Query.Reject
                ? throw new DeadLetterMessageException("This dinner is unavailable.")
                : Task.FromResult("Risotto");
        }
    }

    public class UnavailableBroker : DispatchProxy
    {
        public Exception Failure { get; } = new IOException("Reply connection failed.");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IConnectionFactory.CreateConnectionAsync))
            {
                return Task.FromException<IConnection>(Failure);
            }

            throw new InvalidOperationException($"Unexpected factory call: {targetMethod?.Name}");
        }
    }

    private sealed class FailingHandler(bool permanent, int failures) : ICommandHandler<MakeDinner>
    {
        public List<string> MessageIds { get; } = new();

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            MessageIds.Add(context.MessageId);
            if (permanent)
            {
                throw new DeadLetterMessageException("This dinner cannot be cooked.");
            }

            if (MessageIds.Count <= failures)
            {
                throw new InvalidOperationException("The oven isn't hot yet.");
            }

            return Task.CompletedTask;
        }
    }

    // Exercise the receive loop without starting a consumer or connecting to RabbitMQ.
    public class SettlementChannel : DispatchProxy
    {
        public List<(ulong DeliveryTag, bool Multiple)> Acknowledgements { get; } = new();
        public List<(ulong DeliveryTag, bool Requeue)> Rejections { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IChannel.BasicAckAsync))
            {
                Acknowledgements.Add(((ulong)args![0]!, (bool)args[1]!));
                return ValueTask.CompletedTask;
            }

            if (targetMethod?.Name != nameof(IChannel.BasicRejectAsync))
            {
                throw new InvalidOperationException($"Unexpected channel call: {targetMethod?.Name}");
            }

            Rejections.Add(((ulong)args![0]!, (bool)args[1]!));
            return ValueTask.CompletedTask;
        }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
