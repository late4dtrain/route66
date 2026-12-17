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

public class RabbitMqCommandTransport : ICommandTransport, IBatchTransport
{
    internal DestinationGate? Gate { get; set; }

    Task IBatchTransport.SendBatchAsync<T>(BatchDispatch<T> batch, CancellationToken token) =>
        RabbitMqPublisher.SendBatchAsync(batch, _envelopeFactory, _serializer, _connection, Gate, _metrics,
            string.Empty, _queueName, true, token);

    private readonly RabbitMqConnection _connection;
    private readonly string _queueName;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    public RabbitMqCommandTransport(
        RabbitMqConnection connection,
        string queueName,
        MessageEnvelopeFactory envelopeFactory,
        IMessageSerializer serializer,
        ILogger? logger = null,
        Route66Metrics? metrics = null)
    {
        _connection = connection;
        _queueName = queueName;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
        _logger = logger ?? NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    // Commands go through the default exchange straight to their queue. They are mandatory: a command that
    // no queue receives fails here instead of being dropped by the broker.
    public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return PublishAsync(message, null, cancellationToken);
    }

    // Routed straight away, then held by the queue until deliverAt. Needs quorum queues on RabbitMQ 4.4 or later;
    // other queue types deliver it immediately. The id is the message's message_id.
    public async Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var messageId = await PublishAsync(message, deliverAt, cancellationToken);

        return new ScheduledMessage(messageId, deliverAt);
    }

    // Returns the message's id. With deliverAt, the receiving quorum queue holds it until then.
    private Task<string> PublishAsync<TCommand>(TCommand message, DateTimeOffset? deliverAt, CancellationToken cancellationToken) where TCommand : ICommand
    {
        var destination = RabbitMqTelemetry.PublishDestination(string.Empty, _queueName);

        return Gate is { } gate
            ? RabbitMqPublisher.SendAdmittedAsync<string>(gate, _metrics, destination, cancellationToken, Publish)
            : MessageSendTelemetry.RecordAsync(_metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination, telemetry => Publish(telemetry, null));

        async Task<string> Publish(MessageSendTelemetry telemetry, AdmissionLease? admission)
        {
            telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, _queueName);
            var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
            telemetry.SetMessage(envelope);
            var properties = RabbitMqMessageFactory.CreateProperties(envelope, deliverAt);

            await RabbitMqPublisher.ConfirmAsync(admission,
                _connection.PublishAsync(string.Empty, _queueName, true, properties, envelope.Data, cancellationToken), cancellationToken);
            if (deliverAt is null)
            {
                RabbitMqLog.CommandSent(_logger, typeof(TCommand).FullName, envelope.Id, _queueName);
            }
            else
            {
                RabbitMqLog.CommandScheduled(_logger, typeof(TCommand).FullName, envelope.Id, _queueName, deliverAt.Value);
            }

            return envelope.Id;
        }
    }

    // Quorum queues can't remove a particular waiting message, so a scheduled message can't be withdrawn.
    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        RabbitMqLog.ScheduledMessageNotCancelled(_logger, scheduledMessageId);
        return Task.FromResult(false);
    }
}
