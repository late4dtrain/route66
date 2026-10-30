using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusEventTransport : IEventTransport
{
    private readonly ServiceBusSender _sender;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;

    public ServiceBusEventTransport(ServiceBusSender sender, MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer, ILogger? logger = null)
    {
        _sender = sender;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);

        await _sender.SendMessageAsync(ServiceBusMessageFactory.Create(envelope), cancellationToken);
        ServiceBusLog.EventPublished(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath);
    }

    // Service Bus holds the message and enqueues it at deliverAt. ScheduleMessageAsync returns the sequence number
    // that cancelling needs, but can't schedule messages over 1 MB.
    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var sequenceNumber = await _sender.ScheduleMessageAsync(ServiceBusMessageFactory.Create(envelope), deliverAt, cancellationToken);
        ServiceBusLog.MessageScheduled(_logger, typeof(TEvent).FullName, envelope.Id, _sender.EntityPath, deliverAt, sequenceNumber);

        return new ScheduledMessage(ServiceBusScheduledMessages.ToId(sequenceNumber), deliverAt);
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return ServiceBusScheduledMessages.CancelAsync(_sender, scheduledMessageId, _logger, cancellationToken);
    }
}
