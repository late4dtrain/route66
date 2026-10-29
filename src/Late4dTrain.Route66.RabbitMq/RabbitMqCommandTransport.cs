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
}
