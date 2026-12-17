using System;
using System.Collections.Generic;
using System.Globalization;
using Late4dTrain.Route66.Messaging;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

// CloudEvents has no binding for AMQP 0-9-1, so this follows the binary content mode of its AMQP 1.0 binding, with headers
// in place of application properties: the body is the data, datacontenttype is content_type, and every other attribute is
// a header with the cloudEvents_ prefix. message_id, correlation_id, type and timestamp are set too, for RabbitMQ tooling.
internal static class RabbitMqMessageFactory
{
    // Quorum queues (RabbitMQ 4.4+) hold a message with this header until the time it gives, in Unix milliseconds.
    // Other queue types ignore it and deliver straight away.
    public const string DeliveryTimeHeader = "x-opt-delivery-time";

    public static BasicProperties CreateProperties(MessageEnvelope envelope, DateTimeOffset? deliverAt = null)
    {
        var headers = new Dictionary<string, object?>
        {
            [CloudEventAttributes.AmqpPrefix + CloudEventAttributes.SpecVersion] = MessageEnvelope.SpecVersion,
            [CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Id] = envelope.Id,
            [CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Source] = envelope.Source,
            [CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Type] = envelope.Type,
            [CloudEventAttributes.AmqpPrefix + CloudEventAttributes.CorrelationId] = envelope.CorrelationId
        };

        // AMQP 0-9-1 timestamps only have whole seconds. Keep the precise CloudEvents time in a header.
        if (envelope.Event.OccurredAt is { } time)
        {
            headers[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Time] = time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }
        AmqpCloudEventReader.AddMetadata(envelope, (name, value) => headers[name] = value);

        if (envelope.CausationId is not null)
        {
            headers[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.CausationId] = envelope.CausationId;
        }

        if (envelope.TraceParent is not null)
        {
            headers[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.TraceParent] = envelope.TraceParent;
        }

        if (envelope.TraceState is { Length: > 0 })
        {
            headers[CloudEventAttributes.AmqpPrefix + CloudEventAttributes.TraceState] = envelope.TraceState;
        }

        if (deliverAt is not null)
        {
            // RabbitMQ expects this header as a long.
            headers[DeliveryTimeHeader] = deliverAt.Value.ToUnixTimeMilliseconds();
        }

        var properties = new BasicProperties
        {
            MessageId = envelope.Id,
            CorrelationId = envelope.CorrelationId,
            Type = envelope.Type,
            ContentType = envelope.DataContentType,
            Persistent = true,
            Headers = headers
        };
        if (envelope.Event.OccurredAt is { } timestamp)
        {
            properties.Timestamp = new AmqpTimestamp(timestamp.ToUnixTimeSeconds());
        }
        return properties;
    }

    // A query, which expires from its queue once nobody is waiting for its answer. Not persistent: it's no use after a
    // broker restart. RabbitMqQueryChannel adds the reply_to.
    public static BasicProperties CreateQueryProperties(MessageEnvelope envelope, TimeSpan timeout)
    {
        var properties = CreateProperties(envelope);
        properties.Persistent = false;
        properties.Expiration = ((long)Math.Ceiling(timeout.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);

        return properties;
    }

    // An answer, which direct reply-to delivers straight to the waiting channel, never to a queue.
    public static BasicProperties CreateAnswerProperties(MessageEnvelope envelope)
    {
        var properties = CreateProperties(envelope);
        properties.Persistent = false;

        return properties;
    }
}
