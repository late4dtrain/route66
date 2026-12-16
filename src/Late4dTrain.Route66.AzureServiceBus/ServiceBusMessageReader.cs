using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.AzureServiceBus;

// The reverse of ServiceBusMessageFactory: reads the CloudEvent back from the application properties.
internal static class ServiceBusMessageReader
{
    public static MessageEnvelope? TryRead(ServiceBusReceivedMessage message, out string? rejectionReason)
    {
        // The SDK throws when Body is read on AMQP value or sequence sections.
        var bodyType = message.GetRawAmqpMessage().Body.BodyType;
        if (bodyType != AmqpMessageBodyType.Data)
        {
            rejectionReason = $"Unsupported AMQP body type {bodyType}. Route66 expects Data.";
            return null;
        }

        return AmqpCloudEventReader.TryRead(
            name => message.ApplicationProperties.TryGetValue(name, out var value) ? value : null,
            message.ContentType,
            message.MessageId,
            message.Body.ToMemory(),
            out rejectionReason);
    }
}
