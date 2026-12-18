namespace Late4dTrain.Route66.Messaging;

// A message ready to send, described by the CloudEvents 1.0 context attributes and the CloudEvents Correlation and
// Distributed Tracing extensions.
// Broker transports map it onto their own message properties; see CloudEventAttributes for the attribute names.
public class MessageEnvelope
{
    public const string SpecVersion = "1.0";

    public MessageEnvelope(
        string id,
        string source,
        string type,
        DateTimeOffset time,
        string dataContentType,
        string correlationId,
        string? causationId,
        ReadOnlyMemory<byte> data,
        string? traceParent = null,
        string? traceState = null)
    {
        Id = id;
        Source = source;
        Type = type;
        Time = time;
        Event = new EventMetadata(time);
        DataContentType = dataContentType;
        CorrelationId = correlationId;
        CausationId = causationId;
        Data = data;
        TraceParent = traceParent;
        TraceState = traceState;
    }

    // Unique for every send, so consumers and broker duplicate detection can recognise a redelivery.
    public string Id { get; }
    public bool UsedNativeMessageId { get; init; }

    // The application that sent the message, as a URI-reference.
    public string Source { get; }

    // The logical message type name; see MessageTypeAttribute.
    public string Type { get; }

    public DateTimeOffset Time { get; }
    public EventMetadata Event { get; init; }
    public string DataContentType { get; }
    public string CorrelationId { get; }

    // The id of the message whose handler sent this one, or null when it wasn't sent from a handler.
    public string? CausationId { get; }

    /// <summary>Check the supplied identifiers and source before processing a delivery or saving it for replay.</summary>
    public bool HasValidIdentity() =>
        MessageMetadata.IsValidIdentity(Id, CorrelationId, CausationId) && DeliveryIdentity.IsUnicode(Source);

    public ReadOnlyMemory<byte> Data { get; }

    // The W3C trace context of the span the message was sent from, so a receiver's spans join the same trace. Null when
    // nothing was being traced.
    public string? TraceParent { get; }
    public string? TraceState { get; }
}
