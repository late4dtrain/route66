namespace Late4dTrain.Route66.Diagnostics;

// Attribute names from the OpenTelemetry semantic conventions for messaging and for CloudEvents, and Route66's own.
internal static class MessagingTags
{
    public const string System = "messaging.system";
    public const string OperationName = "messaging.operation.name";
    public const string OperationType = "messaging.operation.type";
    public const string DestinationName = "messaging.destination.name";
    public const string SubscriptionName = "messaging.destination.subscription.name";
    public const string MessageId = "messaging.message.id";
    public const string ConversationId = "messaging.message.conversation_id";
    public const string ErrorType = "error.type";

    public const string CloudEventId = "cloudevents.event_id";
    public const string CloudEventSource = "cloudevents.event_source";
    public const string CloudEventType = "cloudevents.event_type";
    public const string CloudEventSpecVersion = "cloudevents.event_spec_version";

    public const string Route66MessageType = "route66.message.type";
    public const string Route66MessageKind = "route66.message.kind";
    public const string Route66MessageId = "route66.message.id";
    public const string Route66CorrelationId = "route66.message.correlation_id";
    public const string Route66CausationId = "route66.message.causation_id";
}
