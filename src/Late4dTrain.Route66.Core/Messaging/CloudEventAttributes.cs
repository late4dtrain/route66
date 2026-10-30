namespace Late4dTrain.Route66.Messaging;

// Attribute names from the CloudEvents 1.0 specification and its Correlation extension.
public static class CloudEventAttributes
{
    public const string SpecVersion = "specversion";
    public const string Id = "id";
    public const string Source = "source";
    public const string Type = "type";
    public const string Time = "time";
    public const string DataContentType = "datacontenttype";
    public const string CorrelationId = "correlationid";
    public const string CausationId = "causationid";

    // The Distributed Tracing extension: the W3C trace context of the span that sent the message.
    public const string TraceParent = "traceparent";
    public const string TraceState = "tracestate";

    // The CloudEvents AMQP binding puts this in front of each attribute it carries as an application property.
    // The binding allows "cloudEvents:" too, but prefers "_" for JMS compatibility.
    public const string AmqpPrefix = "cloudEvents_";
}
