using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusEventTransport : IEventTransport
{
    private readonly ServiceBusSender _sender;
    private readonly bool _useSessions;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public ServiceBusEventTransport(
        ServiceBusSender sender,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        ILogger? logger = null,
        Route66Metrics? metrics = null)
    {
        _sender = sender;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _logger = logger ?? NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    public ServiceBusEventTransport(ServiceBusSender sender, MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer, ILogger? logger, Route66Metrics? metrics, bool useSessions)
        : this(sender, envelopeFactory, serializer, logger, metrics) => _useSessions = useSessions;

    private ServiceBusMessage CreateMessage(MessageEnvelope envelope)
    {
        var message = ServiceBusMessageFactory.Create(envelope);
        if (_useSessions)
        {
            var key = envelope.Event.StreamKey;
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
                throw new InvalidOperationException("UseSessions requires an event stream key of 1 to 128 characters.");
            message.SessionId = key;
        }
        return message;
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", _sender.EntityPath, async telemetry =>
        {
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            await _sender.SendMessageAsync(CreateMessage(envelope), cancellationToken);
            ServiceBusLog.EventPublished(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath);
        });
    }

    // Service Bus holds the message and enqueues it at deliverAt. ScheduleMessageAsync returns the sequence number
    // that cancelling needs, but can't schedule messages over 1 MB.
    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "schedule", _sender.EntityPath, async telemetry =>
        {
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            var sequenceNumber = await _sender.ScheduleMessageAsync(CreateMessage(envelope), deliverAt, cancellationToken);
            ServiceBusLog.MessageScheduled(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath, deliverAt, sequenceNumber);

            return new ScheduledMessage(ServiceBusScheduledMessages.ToId(sequenceNumber), deliverAt);
        });
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return ServiceBusScheduledMessages.CancelAsync(_sender, scheduledMessageId, _logger, cancellationToken);
    }
}
