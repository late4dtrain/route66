using System.Collections.Concurrent;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusReceiveFixture
{
    public void GivenMetrics(Diagnostics.Route66Metrics metrics) => _services.AddSingleton(metrics);

    internal static string ReceiverSettings => ConnectionString;

    // Well-formed but fake. Processors only connect when started, and these tests hand messages to the loop directly.
    private const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    private static readonly MessageMetadata SendersHandledMessage = new("senders-message-id", "senders-conversation", null);

    private readonly ConcurrentQueue<(MakeDinner Message, string MessageId, string CorrelationId, string? CausationId)> _handled = new();
    private readonly List<string> _attemptIds = new();
    private readonly RecordingServiceBusReceiver _receiver = new();
    private IServiceCollection _services = new ServiceCollection();
    private ServiceProvider? _serviceProvider;
    private string? _sentMessageId;
    private ServiceBusMessage? _sentMessage;
    private Action? _registerAction;

    public void GivenAnApplicationThatReceivesMakeDinnerFromAQueue()
    {
        _services = new ServiceCollection();
        _services.AddSingleton(_handled);
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Receive<MakeDinner>().From("make-dinner"));
        });
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void GivenAnApplicationThatRemembersHandledMessagesInAMemoryCache()
    {
        _services = new ServiceCollection();
        _services.AddDistributedMemoryCache();
        _services.AddSingleton(_handled);
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.RememberHandledMessages(TimeSpan.FromHours(1));
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Receive<MakeDinner>().From("make-dinner"));
        });
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenTheSameMakeDinnerArrivesTwice()
    {
        WhenAMakeDinnerSentFromAnotherHandlerArrives();
        Deliver(AsReceived(_sentMessage!));
    }

    public async Task WhenDeliveringWithRetriesAsync(int failures, bool permanent = false, RetryExhaustionAction? onExhaustion = null)
    {
        _services.AddTransient<ICommandHandler<MakeDinner>>(_ => new RetryingHandler(_attemptIds, failures));
        _services.AddRoute66(routes =>
        {
            routes.UseAzureServiceBus(ConnectionString, bus => bus.Receive<MakeDinner>().From("make-dinner"));
            routes.UseRecoverability<MakeDinner>(options =>
            {
                options.MaxRetries = 2;
                options.InitialDelay = TimeSpan.Zero;
                if (onExhaustion.HasValue)
                {
                    options.OnExhaustion = onExhaustion.Value;
                }
            });
        });

        await using var provider = _services.BuildServiceProvider();
        var envelope = await provider.GetRequiredService<MessageEnvelopeFactory>()
            .CreateAsync(new MakeDinner(Guid.NewGuid(), Refuse: false, DeadLetter: permanent), new SystemTextJsonMessageSerializer());
        _sentMessageId = envelope.Id;
        var message = AsReceived(ServiceBusMessageFactory.Create(envelope));
        await provider.GetRequiredService<ServiceBusReceiveLoop>()
            .HandleAsync(new ProcessMessageEventArgs(message, _receiver, CancellationToken.None));
    }

    public void ThenEachAttemptShouldHaveTheIncomingId(int attempts)
    {
        _attemptIds.ShouldBe(Enumerable.Repeat(_sentMessageId!, attempts));
    }

    public void ThenTheDeadLetterShouldIncludeTheFailure(string message)
    {
        _receiver.DeadLetterReason.ShouldBe(ServiceBusReceiveLoop.RejectedDeadLetterReason);
        _receiver.DeadLetterDescription.ShouldNotBeNull().ShouldContain(message, Case.Sensitive);
    }

    public void ThenItsHandlerShouldHaveRunOnceAndBothDeliveriesBeCompleted()
    {
        _handled.ShouldHaveSingleItem();
        _receiver.Settlements.ShouldBe(new[] { "completed", "completed" });
    }

    public void GivenReceiveRoutesForAQueueAndATopicSubscription()
    {
        _services = new ServiceCollection();
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddRoute66(route66Options =>
        {
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus =>
            {
                serviceBus.Receive<MakeDinner>().From("make-dinner");
                serviceBus.Receive<DinnerIsReady>().From("dinner-is-ready", "kitchen");
            });
        });
    }

    public void WhenBuildingTheServiceProvider()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenReceivingACommandThatHasNoHandler()
    {
        _registerAction = () => new ServiceCollection().AddRoute66(route66Options =>
        {
            route66Options.UseAzureServiceBus(ConnectionString, serviceBus => serviceBus.Receive<MakeDinner>().From("make-dinner"));
        });
    }

    // Built by the sending side exactly as it would be sent, from inside another handler.
    public void WhenAMakeDinnerSentFromAnotherHandlerArrives()
    {
        MessageEnvelope envelope;
        using (MessageScope.BeginHandling(SendersHandledMessage))
        {
            envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
                .CreateAsync(new MakeDinner(Guid.NewGuid(), Refuse: false), new SystemTextJsonMessageSerializer())
                .GetAwaiter()
                .GetResult();
        }

        _sentMessageId = envelope.Id;
        _sentMessage = ServiceBusMessageFactory.Create(envelope);
        Deliver(AsReceived(_sentMessage));
    }

    public void WhenAMakeDinnerItsHandlerRefusesArrives()
    {
        var envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(new MakeDinner(Guid.NewGuid(), Refuse: true), new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();

        Deliver(AsReceived(ServiceBusMessageFactory.Create(envelope)));
    }

    public void WhenAMakeDinnerItsHandlerPermanentlyRejectsArrives()
    {
        var envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(new MakeDinner(Guid.NewGuid(), Refuse: false, DeadLetter: true), new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();

        Deliver(AsReceived(ServiceBusMessageFactory.Create(envelope)));
    }

    public void WhenACloudEventOfAnotherTypeArrives()
    {
        var envelope = new MessageEnvelopeFactory(new Uri("https://late4dtrain.com/route66-tests"))
            .CreateAsync(new CancelDinner(Guid.NewGuid()), new SystemTextJsonMessageSerializer())
            .GetAwaiter()
            .GetResult();

        Deliver(AsReceived(ServiceBusMessageFactory.Create(envelope)));
    }

    public void WhenAnUnsupportedBodyArrives(AmqpMessageBodyType type)
    {
        Deliver(UnsupportedAmqpMessage.Create(type));
    }

    public void WhenAMessageWithoutCloudEventsPropertiesArrives()
    {
        Deliver(ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"), messageId: "plain-message", contentType: "application/json"));
    }

    public void ThenTheHandlerShouldHaveRunInTheSendersConversation()
    {
        var handled = _handled.ShouldHaveSingleItem();

        handled.MessageId.ShouldBe(_sentMessageId);
        handled.CorrelationId.ShouldBe("senders-conversation");
        handled.CausationId.ShouldBe("senders-message-id");
    }

    public void ThenTheMessageShouldBe(string settlement)
    {
        _receiver.Settlements.ShouldBe(new[] { settlement });
    }

    public void ThenItShouldBeDeadLetteredBecause(string description)
    {
        _receiver.DeadLetterReason.ShouldBe("Route66.Rejected");
        _receiver.DeadLetterDescription.ShouldBe(description);
    }

    public void ThenThereShouldBeTwoReceiveLoopsAndOneHostedService()
    {
        var serviceProvider = _serviceProvider!;

        serviceProvider.GetServices<ServiceBusReceiveLoop>().Count().ShouldBe(2);
        serviceProvider.GetServices<IHostedService>().ShouldHaveSingleItem();
    }

    public void ThenRegistrationShouldFailBecauseTheCommandHasNoHandler()
    {
        _registerAction.ShouldNotBeNull();

        _registerAction!.ShouldThrow<InvalidOperationException>().Message.ShouldBe($"No command handler registered for command type {typeof(MakeDinner).FullName}");
    }

    private void Deliver(ServiceBusReceivedMessage message)
    {
        var receiveLoop = _serviceProvider!.GetServices<ServiceBusReceiveLoop>().Single();

        receiveLoop.HandleAsync(new ProcessMessageEventArgs(message, _receiver, CancellationToken.None)).GetAwaiter().GetResult();
    }

    // What the receiving side gets for a message the sending side built.
    internal static ServiceBusReceivedMessage AsReceived(ServiceBusMessage sent)
    {
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: sent.Body,
            messageId: sent.MessageId,
            correlationId: sent.CorrelationId,
            contentType: sent.ContentType,
            properties: sent.ApplicationProperties);
    }

    [MessageType("com.late4dtrain.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId, bool Refuse, bool DeadLetter = false) : ICommand;

    [MessageType("com.late4dtrain.dinner.cancel.v1")]
    public sealed record CancelDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    private sealed class RetryingHandler(List<string> attempts, int failures) : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            attempts.Add(context.MessageId);
            if (context.Message.DeadLetter)
            {
                throw new DeadLetterMessageException("No dinner today.");
            }

            return attempts.Count <= failures
                ? Task.FromException(new InvalidOperationException("The oven isn't hot yet."))
                : Task.CompletedTask;
        }
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ConcurrentQueue<(MakeDinner, string, string, string?)>? _handled;

        public MakeDinnerHandler(IServiceProvider serviceProvider)
        {
            _handled = serviceProvider.GetService<ConcurrentQueue<(MakeDinner, string, string, string?)>>();
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            if (context.Message.DeadLetter)
            {
                throw new DeadLetterMessageException("No dinner today.");
            }

            if (context.Message.Refuse)
            {
                throw new InvalidOperationException("No dinner today.");
            }

            _handled?.Enqueue((context.Message, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }
}
