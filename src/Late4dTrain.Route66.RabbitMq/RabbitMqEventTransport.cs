using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.RabbitMq;

public class RabbitMqEventTransport : IEventTransport, IBatchTransport
{
    internal DestinationGate? Gate { get; set; }

    Task IBatchTransport.SendBatchAsync<T>(BatchDispatch<T> batch, CancellationToken token) =>
        RabbitMqPublisher.SendBatchAsync(batch, _envelopeFactory, _serializer, _connection, Gate, _metrics,
            _exchangeName, _routingKey, _requireRoute, token);

    private readonly RabbitMqConnection _connection;
    private readonly string _exchangeName;
    private readonly string _routingKey;
    private readonly bool _requireRoute;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public RabbitMqEventTransport(
        RabbitMqConnection connection,
        string exchangeName,
        string routingKey,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        ILogger? logger = null,
        Route66Metrics? metrics = null)
        : this(connection, exchangeName, routingKey, envelopeFactory, serializer, logger, metrics, requireRoute: false)
    {
    }

    public RabbitMqEventTransport(
        RabbitMqConnection connection,
        string exchangeName,
        string routingKey,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        ILogger? logger,
        Route66Metrics? metrics,
        bool requireRoute)
    {
        _connection = connection;
        _exchangeName = exchangeName;
        _routingKey = routingKey;
        _requireRoute = requireRoute;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _logger = logger ?? NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    // Zero subscribers are allowed unless this event route opts into mandatory publishing.
    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return PublishAsync(message, null, cancellationToken);
    }

    // Routed straight away, then held by the queue until deliverAt. Needs quorum queues on RabbitMQ 4.4 or later;
    // other queue types deliver it immediately. The id is the message's message_id.
    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var messageId = await PublishAsync(message, deliverAt, cancellationToken);

        return new ScheduledMessage(messageId, deliverAt);
    }

    // Returns the message's id. With deliverAt, each receiving quorum queue holds it until then.
    private Task<string> PublishAsync<TEvent>(TEvent message, DateTimeOffset? deliverAt, CancellationToken cancellationToken) where TEvent : IEvent
    {
        var destination = RabbitMqTelemetry.PublishDestination(_exchangeName, _routingKey);

        return Gate is { } gate
            ? RabbitMqPublisher.SendAdmittedAsync<string>(gate, _metrics, destination, cancellationToken, Publish)
            : MessageSendTelemetry.RecordAsync(_metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination, telemetry => Publish(telemetry, null));

        async Task<string> Publish(MessageSendTelemetry telemetry, AdmissionLease? admission)
        {
            if (_routingKey.Length > 0)
            {
                telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, _routingKey);
            }

            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);
            var properties = RabbitMqMessageFactory.CreateProperties(envelope, deliverAt);

            await RabbitMqPublisher.ConfirmAsync(admission,
                _connection.PublishAsync(_exchangeName, _routingKey, _requireRoute, properties, envelope.Data, cancellationToken), cancellationToken);
            if (deliverAt is null)
            {
                RabbitMqLog.EventPublished(_logger, typeof(TEvent).FullName, envelope.Id, _exchangeName, _routingKey);
            }
            else
            {
                RabbitMqLog.EventScheduled(_logger, typeof(TEvent).FullName, envelope.Id, _exchangeName, _routingKey, deliverAt.Value);
            }

            return envelope.Id;
        }
    }

    // Quorum queues can't remove a particular waiting message, so a scheduled message can't be withdrawn.
    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        RabbitMqLog.ScheduledMessageNotCancelled(_logger, scheduledMessageId);
        return Task.FromResult(false);
    }
}
