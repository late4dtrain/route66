using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.RabbitMq;

public class RabbitMqEventTransport : IEventTransport
{
    private readonly RabbitMqConnection _connection;
    private readonly string _exchangeName;
    private readonly string _routingKey;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;

    public RabbitMqEventTransport(RabbitMqConnection connection, string exchangeName, string routingKey, MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer)
    {
        _connection = connection;
        _exchangeName = exchangeName;
        _routingKey = routingKey;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
    }

    // Events are not mandatory: an event with no bound queue has zero subscribers, which is allowed.
    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);
        var properties = RabbitMqMessageFactory.CreateProperties(envelope);

        await _connection.PublishAsync(_exchangeName, _routingKey, false, properties, envelope.Data, cancellationToken);
    }
}
