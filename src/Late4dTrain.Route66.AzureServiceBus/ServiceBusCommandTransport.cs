using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.AzureServiceBus;

public class ServiceBusCommandTransport : ICommandTransport
{
    private readonly ServiceBusSender _sender;
    private readonly IMessageSerializer _serializer;

    public ServiceBusCommandTransport(ServiceBusSender sender, IMessageSerializer serializer)
    {
        _sender = sender;
        _serializer = serializer;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var body = await _serializer.SerializeAsync(message, cancellationToken);
        var serviceBusMessage = new ServiceBusMessage(body);
        serviceBusMessage.SetTransportTypeProperty<TCommand>();

        await _sender.SendMessageAsync(serviceBusMessage, cancellationToken);
    }
}
