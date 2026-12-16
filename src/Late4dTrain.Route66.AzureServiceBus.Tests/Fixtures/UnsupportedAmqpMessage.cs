using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

internal static class UnsupportedAmqpMessage
{
    public static ServiceBusReceivedMessage Create(AmqpMessageBodyType type)
    {
        var body = type switch
        {
            AmqpMessageBodyType.Value => AmqpMessageBody.FromValue("{}"),
            AmqpMessageBodyType.Sequence => AmqpMessageBody.FromSequence(new[] { new object[] { "{}" } }),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        var message = new AmqpAnnotatedMessage(body);
        message.Properties.MessageId = new AmqpMessageId("plain-message");
        return ServiceBusReceivedMessage.FromAmqpMessage(message, BinaryData.FromBytes(Guid.NewGuid().ToByteArray()));
    }
}
