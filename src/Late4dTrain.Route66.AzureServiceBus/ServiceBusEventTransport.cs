using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusEventTransport : IEventTransport, IBatchTransport
{
    private readonly ServiceBusSender _sender;
    private readonly bool _useSessions;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly DestinationGate? _capacity;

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

    /// <summary>Use a caller-owned gate shared by every sender to this destination.</summary>
    public ServiceBusEventTransport(ServiceBusSender sender, MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer, ILogger? logger, Route66Metrics? metrics, bool useSessions, DestinationGate? capacity)
        : this(sender, envelopeFactory, serializer, logger, metrics, useSessions) => _capacity = capacity;

    public Task SendBatchAsync<T>(BatchDispatch<T> batch, CancellationToken token) where T : IMessage =>
        ServiceBusPublishing.SendBatchAsync(batch, _sender, _envelopeFactory, _serializer, CreateMessage,
            _metrics, _capacity, token);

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
        return _capacity is null
            ? MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", _sender.EntityPath, telemetry => Send(telemetry, null))
            : ServiceBusPublishing.RecordAdmittedAsync<bool>(_capacity, _metrics, "send", _sender.EntityPath, cancellationToken, Send);

        async Task<bool> Send(MessageSendTelemetry telemetry, AdmissionLease? lease)
        {
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            await ServiceBusPublishing.SendAsync(_sender, CreateMessage(envelope), lease, cancellationToken);
            ServiceBusLog.EventPublished(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath);
            return true;
        }
    }

    // Service Bus holds the message and enqueues it at deliverAt. ScheduleMessageAsync returns the sequence number
    // that cancelling needs, but can't schedule messages over 1 MB.
    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return _capacity is null
            ? MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "schedule", _sender.EntityPath, telemetry => Schedule(telemetry, null))
            : ServiceBusPublishing.RecordAdmittedAsync<ScheduledMessage>(_capacity, _metrics, "schedule", _sender.EntityPath, cancellationToken, Schedule);

        async Task<ScheduledMessage> Schedule(MessageSendTelemetry telemetry, AdmissionLease? lease)
        {
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);

            var sequenceNumber = await ServiceBusPublishing.ScheduleAsync(_sender, CreateMessage(envelope), deliverAt, lease, cancellationToken);
            ServiceBusLog.MessageScheduled(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath, deliverAt, sequenceNumber);

            return new ScheduledMessage(ServiceBusScheduledMessages.ToId(sequenceNumber), deliverAt);
        }
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return ServiceBusScheduledMessages.CancelAsync(_sender, scheduledMessageId, _logger, cancellationToken);
    }
}
