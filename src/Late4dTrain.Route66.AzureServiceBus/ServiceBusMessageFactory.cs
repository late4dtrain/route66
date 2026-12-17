using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.AzureServiceBus;

// Binary content mode of the CloudEvents AMQP binding: the body is the data, datacontenttype is the content type,
// and every other attribute is an application property with the cloudEvents_ prefix. MessageId is set too, so
// Service Bus duplicate detection works.
internal static class ServiceBusMessageFactory
{
    public static ServiceBusMessage Create(MessageEnvelope envelope)
    {
        var serviceBusMessage = new ServiceBusMessage(envelope.Data)
        {
            MessageId = envelope.Id,
            CorrelationId = envelope.CorrelationId,
            ContentType = envelope.DataContentType
        };

        var properties = serviceBusMessage.ApplicationProperties;
        properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.SpecVersion] = MessageEnvelope.SpecVersion;
        properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Id] = envelope.Id;
        properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Source] = envelope.Source;
        properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Type] = envelope.Type;
        // A DateTime goes out as an AMQP timestamp, the binding's native type for time; a DateTimeOffset wouldn't.
        if (envelope.Event.OccurredAt is { } time)
        {
            properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Time] = time.UtcDateTime;
        }
        AmqpCloudEventReader.AddMetadata(envelope, (name, value) => properties[name] = value);
        properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.CorrelationId] = envelope.CorrelationId;

        if (envelope.CausationId is not null)
        {
            properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.CausationId] = envelope.CausationId;
        }

        if (envelope.TraceParent is not null)
        {
            properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.TraceParent] = envelope.TraceParent;
        }

        if (envelope.TraceState is { Length: > 0 })
        {
            properties[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.TraceState] = envelope.TraceState;
        }

        return serviceBusMessage;
    }
}
