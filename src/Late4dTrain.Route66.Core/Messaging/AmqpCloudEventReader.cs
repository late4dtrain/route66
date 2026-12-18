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
        out string? rejectionReason) =>
        TryRead(readProperty, contentType, nativeMessageId, data, out rejectionReason, Array.Empty<string>());

    public static MessageEnvelope? TryRead(
        Func<string, object?> readProperty, string? contentType, string? nativeMessageId, ReadOnlyMemory<byte> data,
        out string? rejectionReason, IEnumerable<string> propertyNames)
    {
        try
        {
            return ReadEnvelope(readProperty, contentType, nativeMessageId, data, out rejectionReason, propertyNames);
        }
        catch (DecoderFallbackException)
        {
            rejectionReason = "Invalid UTF-8 in event properties.";
            return null;
        }
    }

    private static MessageEnvelope? ReadEnvelope(
        Func<string, object?> readProperty, string? contentType, string? nativeMessageId, ReadOnlyMemory<byte> data,
        out string? rejectionReason, IEnumerable<string> propertyNames)
    {
        object? Raw(string key) => readProperty(CloudEventAttributes.AmqpPrefix + key) ?? readProperty(ColonPrefix + key);
        string? Read(string attribute) => AsString(Raw(attribute));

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

        var rawId = Raw(CloudEventAttributes.Id);
        var rawSource = Raw(CloudEventAttributes.Source);
        var rawCorrelation = Raw(CloudEventAttributes.CorrelationId);
        var rawCausation = Raw(CloudEventAttributes.CausationId);
        if (!IsIdentityValue(rawId) || !IsIdentityValue(rawSource) ||
            !IsIdentityValue(rawCorrelation) || !IsIdentityValue(rawCausation))
        {
            rejectionReason = "Invalid CloudEvents identity field.";
            return null;
        }
        var attributeId = AsString(rawId);
        var id = attributeId ?? nativeMessageId;
        if (string.IsNullOrEmpty(id))
        {
            rejectionReason = "The message has no CloudEvents id or message id.";
            return null;
        }

        var correlation = AsString(rawCorrelation) ?? id;
        var causation = AsString(rawCausation);
        if (!MessageMetadata.IsValidIdentity(id, correlation, causation))
        {
            rejectionReason = "Invalid CloudEvents identity field.";
            return null;
        }

        var occurredAt = ReadTime(Raw(CloudEventAttributes.Time));
        EventMetadata metadata;
        try
        {
            var extensions = new Dictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in propertyNames)
            {
                var attribute = key.StartsWith(CloudEventAttributes.AmqpPrefix, StringComparison.Ordinal)
                    ? key.Substring(CloudEventAttributes.AmqpPrefix.Length)
                    : key.StartsWith(ColonPrefix, StringComparison.Ordinal) ? key.Substring(ColonPrefix.Length) : null;
                if ((attribute ?? key).ToLowerInvariant() is "endpoint" or "route66endpoint" or "recoveryendpoint")
                    throw new FormatException();
                if (attribute is null) continue;
                if (!seen.Add(attribute)) throw new FormatException();
                // Only an absent attribute can use the native ID or start a new conversation.
                if (attribute == CloudEventAttributes.Id && rawId is null ||
                    attribute == CloudEventAttributes.CorrelationId && rawCorrelation is null ||
                    attribute == CloudEventAttributes.CausationId && rawCausation is null)
                    throw new FormatException();
                if (EventMetadata.IsReserved(attribute)) continue;
                EventMetadata.ValidateName(attribute);
                if (extensions.Count >= 16 || !extensions.TryAdd(attribute, Text(readProperty(key)) ?? throw new FormatException()))
                    throw new FormatException();
            }
            string? Attribute(string name) => Text(Raw(name));
            long? sequence = null;
            if (Attribute("sequence") is { } value)
                sequence = long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
            metadata = new EventMetadata(occurredAt, Attribute("subject"), Attribute("dataschema"), extensions,
                Attribute("streamkey"), sequence);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            rejectionReason = "Invalid or conflicting event metadata.";
            return null;
        }
        rejectionReason = null;

        // A message without a correlation id starts its own conversation, as one sent outside a handler would.
        return new MessageEnvelope(
            id!,
            AsString(rawSource) ?? string.Empty,
            type!,
            occurredAt ?? DateTimeOffset.UtcNow,
            contentType ?? string.Empty,
            correlation!,
            causation,
            data,
            Read(CloudEventAttributes.TraceParent),
            Read(CloudEventAttributes.TraceState))
        { Event = metadata, UsedNativeMessageId = attributeId is null };
    }

    public static void AddMetadata(MessageEnvelope envelope, Action<string, string> writeProperty)
    {
        var metadata = envelope.Event;
        void Write(string name, string? value)
        {
            if (value is not null) writeProperty(CloudEventAttributes.AmqpPrefix + name, value);
        }
        Write("subject", metadata.Subject);
        Write("dataschema", metadata.Schema);
        Write("streamkey", metadata.StreamKey);
        Write("sequence", metadata.Sequence?.ToString(CultureInfo.InvariantCulture));
        foreach (var pair in metadata.Extensions) Write(pair.Key, pair.Value);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static bool IsIdentityValue(object? value) => value switch
    {
        null or byte[] or Guid or sbyte or byte or short or ushort or int or uint or long or ulong => true,
        Uri uri => DeliveryIdentity.IsUnicode(uri.ToString()),
        string text => DeliveryIdentity.IsUnicode(text),
        _ => false
    };

    private static string? Text(object? value) => value switch
    {
        null => null,
        string text => text,
        byte[] bytes when bytes.Length <= 4096 => StrictUtf8.GetString(bytes),
        _ => throw new FormatException()
    };

    private static string? AsString(object? value)
    {
        return value switch
        {
            null => null,
            string text => text,
            byte[] utf8 => StrictUtf8.GetString(utf8),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }

    // time is optional in CloudEvents; a message without it is treated as sent when it was received.
    private static DateTimeOffset? ReadTime(object? value)
    {
        return value switch
        {
            DateTimeOffset time => time,
            DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
            _ when AsString(value) is { } text
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) => time,
            _ => null
        };
    }
}
