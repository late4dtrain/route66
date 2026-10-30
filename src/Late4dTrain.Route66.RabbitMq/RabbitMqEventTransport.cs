using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.RabbitMq;

public class RabbitMqEventTransport : IEventTransport
{
    private readonly RabbitMqConnection _connection;
    private readonly string _exchangeName;
    private readonly string _routingKey;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;

    public RabbitMqEventTransport(RabbitMqConnection connection, string exchangeName, string routingKey, MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer, ILogger? logger = null)
    {
        _connection = connection;
        _exchangeName = exchangeName;
        _routingKey = routingKey;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _logger = logger ?? NullLogger.Instance;
    }

    // Events are not mandatory: an event with no bound queue has zero subscribers, which is allowed.
    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var properties = RabbitMqMessageFactory.CreateProperties(envelope);

        await _connection.PublishAsync(_exchangeName, _routingKey, false, properties, envelope.Data, cancellationToken);
        RabbitMqLog.EventPublished(_logger, typeof(TEvent).FullName, envelope.Id, _exchangeName, _routingKey);
    }

    // Routed straight away, then held by the queue until deliverAt. Needs quorum queues on RabbitMQ 4.4 or later;
    // other queue types deliver it immediately. The id is the message's message_id.
    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var properties = RabbitMqMessageFactory.CreateProperties(envelope, deliverAt);

        await _connection.PublishAsync(_exchangeName, _routingKey, false, properties, envelope.Data, cancellationToken);
        RabbitMqLog.EventScheduled(_logger, typeof(TEvent).FullName, envelope.Id, _exchangeName, _routingKey, deliverAt);

        return new ScheduledMessage(envelope.Id, deliverAt);
    }

    // Quorum queues can't remove a particular waiting message, so a scheduled message can't be withdrawn.
    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        RabbitMqLog.ScheduledMessageNotCancelled(_logger, scheduledMessageId);
        return Task.FromResult(false);
    }
}
