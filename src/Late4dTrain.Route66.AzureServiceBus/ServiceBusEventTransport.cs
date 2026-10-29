using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusEventTransport : IEventTransport
{
    private readonly ServiceBusSender _sender;
    private readonly MessageEnvelopeFactory _envelopeFactory;
    private readonly IMessageSerializer _serializer;

    public ServiceBusEventTransport(ServiceBusSender sender, MessageEnvelopeFactory envelopeFactory, IMessageSerializer serializer)
    {
        _sender = sender;
        _envelopeFactory = envelopeFactory;
        _serializer = serializer;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var envelope = await _envelopeFactory.CreateAsync(message, _serializer, cancellationToken);

        await _sender.SendMessageAsync(ServiceBusMessageFactory.Create(envelope), cancellationToken);
    }
}
