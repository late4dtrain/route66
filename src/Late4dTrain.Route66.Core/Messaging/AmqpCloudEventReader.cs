using System.Globalization;
using System.Text;

namespace Late4dTrain.Route66.Messaging;

// Reads a binary-mode CloudEvent back from AMQP-style message properties: Service Bus application properties or RabbitMQ
// headers. Accepts both prefixes the AMQP binding allows, so CloudEvents from other producers can be read too.
public static class AmqpCloudEventReader
{
    private const string ColonPrefix = "cloudEvents:";

    // readProperty returns a property's value, or null when it is missing. Values can be strings, UTF-8 bytes (as
    // RabbitMQ delivers strings), or timestamps. Returns null, with the reason, when the message isn't a CloudEvent this
    // version of the spec describes.
    public static MessageEnvelope? TryRead(
        Func<string, object?> readProperty,
        string? contentType,
        string? nativeMessageId,
        ReadOnlyMemory<byte> data,
        out string? rejectionReason)
    {
        string? Read(string attribute)
        {
            return AsString(readProperty(CloudEventAttributes.AmqpPrefix + attribute) ?? readProperty(ColonPrefix + attribute));
        }

        var specVersion = Read(CloudEventAttributes.SpecVersion);
        if (specVersion is not null && specVersion != MessageEnvelope.SpecVersion)
        {
            rejectionReason = $"CloudEvents spec version {specVersion} isn't supported; expected {MessageEnvelope.SpecVersion}.";
            return null;
        }

        var type = Read(CloudEventAttributes.Type);
        if (string.IsNullOrEmpty(type))
        {
            rejectionReason = "The message has no CloudEvents type, so there's no way to tell what it is.";
            return null;
        }

        var id = Read(CloudEventAttributes.Id) ?? nativeMessageId;
        if (string.IsNullOrEmpty(id))
        {
            rejectionReason = "The message has no CloudEvents id or message id.";
            return null;
        }

        rejectionReason = null;

        return new MessageEnvelope(
            id!,
            Read(CloudEventAttributes.Source) ?? string.Empty,
            type!,
            ReadTime(readProperty(CloudEventAttributes.AmqpPrefix + CloudEventAttributes.Time) ?? readProperty(ColonPrefix + CloudEventAttributes.Time)),
            contentType ?? string.Empty,
            // A message without a correlation id starts its own conversation, as one sent outside a handler would.
            Read(CloudEventAttributes.CorrelationId) ?? id!,
            Read(CloudEventAttributes.CausationId),
            data,
            Read(CloudEventAttributes.TraceParent),
            Read(CloudEventAttributes.TraceState));
    }

    private static string? AsString(object? value)
    {
        return value switch
        {
            null => null,
            string text => text,
            byte[] utf8 => Encoding.UTF8.GetString(utf8),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }

    // time is optional in CloudEvents; a message without it is treated as sent when it was received.
    private static DateTimeOffset ReadTime(object? value)
    {
        return value switch
        {
            DateTimeOffset time => time,
            DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
            _ when AsString(value) is { } text
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) => time,
            _ => DateTimeOffset.UtcNow
        };
    }
}
