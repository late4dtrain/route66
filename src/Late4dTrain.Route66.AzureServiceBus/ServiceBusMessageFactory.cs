using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.AzureServiceBus;

internal static class ServiceBusMessageFactory
{
    public static async Task<ServiceBusMessage> CreateAsync<TMessage>(TMessage message, IMessageSerializer serializer, CancellationToken cancellationToken)
        where TMessage : IMessage
    {
        var body = await serializer.SerializeAsync(message, cancellationToken);
        var serviceBusMessage = new ServiceBusMessage(body)
        {
            CorrelationId = message.CorrelationId.ToString()
        };

        serviceBusMessage.ApplicationProperties[MessageTypeHeader.Name] = MessageTypeHeader.GetValue(typeof(TMessage));

        return serviceBusMessage;
    }
}
