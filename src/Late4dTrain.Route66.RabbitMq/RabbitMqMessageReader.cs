using System;
using Late4dTrain.Route66.Messaging;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

// The reverse of RabbitMqMessageFactory: reads the CloudEvent back from the headers.
internal static class RabbitMqMessageReader
{
    public static MessageEnvelope? TryRead(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, out string? rejectionReason)
    {
        var headers = properties.Headers;

        return AmqpCloudEventReader.TryRead(
            name => headers is not null && headers.TryGetValue(name, out var value) ? value : null,
            properties.ContentType,
            properties.MessageId,
            body,
            out rejectionReason,
            headers?.Keys ?? Array.Empty<string>());
    }
}
