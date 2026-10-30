using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.RabbitMq;

public class RabbitMqCommandTransport : ICommandTransport
{
    private readonly RabbitMqConnection _connection;
    private readonly string _queueName;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;

    public RabbitMqCommandTransport(RabbitMqConnection connection, string queueName, MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer)
    {
        _connection = connection;
        _queueName = queueName;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
    }

    // Commands go through the default exchange straight to their queue. They are mandatory: a command that
    // no queue receives fails here instead of being dropped by the broker.
    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var properties = RabbitMqMessageFactory.CreateProperties(envelope);

        await _connection.PublishAsync(string.Empty, _queueName, true, properties, envelope.Data, cancellationToken);
    }

    // Routed straight away, then held by the queue until deliverAt. Needs quorum queues on RabbitMQ 4.4 or later;
    // other queue types deliver it immediately. The id is the message's message_id.
    public async Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var properties = RabbitMqMessageFactory.CreateProperties(envelope, deliverAt);

        await _connection.PublishAsync(string.Empty, _queueName, true, properties, envelope.Data, cancellationToken);

        return new ScheduledMessage(envelope.Id, deliverAt);
    }

    // Quorum queues can't remove a particular waiting message, so a scheduled message can't be withdrawn.
    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return Task.FromResult(false);
    }
}
