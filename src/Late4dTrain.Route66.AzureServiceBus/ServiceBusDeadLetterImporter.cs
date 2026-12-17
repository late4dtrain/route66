using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.AzureServiceBus;

/// <summary>Manually quarantine messages from this queue or subscription's native dead-letter subqueue.</summary>
public sealed class ServiceBusDeadLetterImporter : IDeadLetterImporter
{
    private readonly ServiceBusClient _client;
    private readonly string _queueOrTopic;
    private readonly string? _subscription;
    private readonly BrokerEndpoint _endpoint;
    private readonly IBrokerRecovery _recovery;
    private readonly Route66Metrics _metrics;
    private readonly bool _useSessions;

    internal ServiceBusDeadLetterImporter(ServiceBusClient client, string queueOrTopic, string? subscription,
        BrokerEndpoint endpoint, IBrokerRecovery recovery, Route66Metrics? metrics = null, bool useSessions = false)
    {
        if (string.IsNullOrWhiteSpace(queueOrTopic) || queueOrTopic.EndsWith("/$DeadLetterQueue", StringComparison.OrdinalIgnoreCase)
            || (subscription is not null && (string.IsNullOrWhiteSpace(subscription)
                || subscription.EndsWith("/$DeadLetterQueue", StringComparison.OrdinalIgnoreCase))))
        {
            throw new ArgumentException("Specify the original queue or topic and subscription.");
        }
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _queueOrTopic = queueOrTopic;
        _subscription = subscription;
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _metrics = metrics ?? Route66Metrics.Shared;
        _useSessions = useSessions;
    }

    public string EndpointId => _endpoint.Id;
    IBrokerRecovery IDeadLetterImporter.Recovery => _recovery;

    /// <summary>Import at most 100 messages per call. Stop after two seconds without a delivery.</summary>
    public async Task<int> ImportAsync(int maximum, CancellationToken cancellationToken = default)
    {
        if (maximum is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter, ReceiveMode = ServiceBusReceiveMode.PeekLock };
        await using var receiver = _subscription is null
            ? _client.CreateReceiver(_queueOrTopic, options)
            : _client.CreateReceiver(_queueOrTopic, _subscription, options);
        var count = 0;
        while (count < maximum)
        {
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(2), cancellationToken);
            if (message is null)
            {
                break;
            }
            await ImportOneAsync(receiver, message, cancellationToken);
            count++;
        }
        return count;
    }

    internal async Task ImportOneAsync(ServiceBusReceiver receiver, ServiceBusReceivedMessage message, CancellationToken token)
    {
        var envelope = ServiceBusMessageReader.TryRead(message, out _, _useSessions);
        using var telemetry = MessageProcessTelemetry.Start(_metrics, ServiceBusTelemetry.MessagingSystem, _queueOrTopic, _subscription, envelope);
        try
        {
            token.ThrowIfCancellationRequested();
            // Forwarded dead letters retain a different original endpoint. Import only at the original source.
            if (!string.IsNullOrEmpty(message.DeadLetterSource))
            {
                throw new InvalidOperationException("Cannot import an auto-forwarded dead letter.");
            }

            // Preserve unsupported AMQP body sections without including mutable delivery counters or lock tokens.
            var raw = message.GetRawAmqpMessage().Body;
            var body = raw.BodyType == AmqpMessageBodyType.Data
                ? message.Body.ToMemory()
                : new AmqpAnnotatedMessage(raw).ToBytes().ToMemory();
            var reference = DeliveryIdentity.ConsumerKey(FormattableString.Invariant(
                $"{_endpoint.Binding}:{message.SequenceNumber}:{message.EnqueuedTime.UtcTicks}"));
            await _recovery.ImportAsync(_endpoint, envelope, reference, body, token);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            telemetry.Failed(error);
            await telemetry.SettleAsync(receiver.EntityPath, "abandon",
                () => new ValueTask(receiver.AbandonMessageAsync(message, cancellationToken: CancellationToken.None)));
            throw;
        }

        // Complete only after the store confirmed quarantine. A lost completion can cause a duplicate import.
        await telemetry.SettleAsync(receiver.EntityPath, "complete",
            () => new ValueTask(receiver.CompleteMessageAsync(message, token)));
    }
}
