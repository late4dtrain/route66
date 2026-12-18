namespace Late4dTrain.Route66.Messaging;

// Where one message sits in its conversation; sent as the CloudEvents id, correlationid and causationid.
public class MessageMetadata
{
    private readonly string? _source;
    private DeliveryIdentity? _identity;

    public MessageMetadata(string messageId, string correlationId, string? causationId)
        : this(messageId, correlationId, causationId, null) { }

    /// <summary>Restore an outgoing message without inventing an occurrence time for older snapshots.</summary>
    public static MessageMetadata FromSnapshot(string messageId, string correlationId, string? causationId, EventMetadata? eventMetadata) =>
        new(messageId, correlationId, causationId, eventMetadata);

    private MessageMetadata(string messageId, string correlationId, string? causationId, EventMetadata? eventMetadata)
    {
        Event = eventMetadata ?? new EventMetadata();
        MessageId = messageId;
        CorrelationId = correlationId;
        CausationId = causationId;
    }

    public string MessageId { get; }
    public string CorrelationId { get; }
    public string? CausationId { get; }

    /// <summary>Check that identifiers survive encoding without replacement or normalization.</summary>
    public static bool IsValidIdentity(string? messageId, string? correlationId, string? causationId) =>
        IsValidIdentifier(messageId) && IsValidIdentifier(correlationId) &&
        (causationId is null || IsValidIdentifier(causationId));

    /// <summary>Validate the original identifiers before accepting an outgoing or durable message.</summary>
    public static void ValidateIdentity(string messageId, string correlationId, string? causationId)
    {
        if (!IsValidIdentity(messageId, correlationId, causationId))
            throw new ArgumentException("Message identifiers must be nonblank Unicode text without control characters.");
    }

    /// <summary>True for nonblank Unicode identifiers without control characters.</summary>
    public static bool IsValidIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        for (var i = 0; i < value!.Length; i++)
        {
            if (char.IsControl(value[i])) return false;
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsSurrogatePair(value, i)) return false;
            i++;
        }
        return true;
    }

    public string? Endpoint { get; }
    public string? Source => _source;
    public string? WireType { get; }
    public EventMetadata Event { get; init; }
    internal IReadOnlyDictionary<string, string>? Propagated { get; }

    internal MessageMetadata(MessageEnvelope envelope, bool canDefer = false, string? endpoint = null,
        EventMetadata? approved = null, IReadOnlyDictionary<string, string>? propagated = null)
        : this(envelope.Id, envelope.CorrelationId, envelope.CausationId, approved ?? envelope.Event.Select(Array.Empty<string>()))
    {
        Endpoint = endpoint;
        WireType = envelope.Type;
        Propagated = propagated;
        _source = envelope.Source ?? string.Empty;
        CanDefer = canDefer;
    }

    public bool IsBrokerDelivery => _source is not null;
    internal bool CanDefer { get; }
    public DeliveryIdentity Identity => _identity ??= new DeliveryIdentity(_source, MessageId, Endpoint);

    // For a message about to be sent. Inside a handler it continues the handled message's conversation and names that
    // message as its cause. Outside, it joins a conversation begun with MessageScope.BeginConversation, or starts its
    // own, with its id as the correlation id. Inside MessageScope.BeginSendingAs, it is the identity given there.
    public static MessageMetadata ForNewMessage()
    {
        var scope = MessageScope.Current;
        if (scope?.SendingAs is { } sendingAs) return Checked(sendingAs);

        var messageId = Guid.NewGuid().ToString();

        var context = MessageScope.PendingEvent?.Inherit(scope?.Propagated)
            ?? new EventMetadata(DateTimeOffset.UtcNow, extensions: scope?.Propagated);
        var created = new MessageMetadata(messageId, scope?.CorrelationId ?? messageId, scope?.MessageId, context);
        return scope is null ? created : Checked(created);

        // Validate before a transport or durable writer can encode two different IDs identically.
        static MessageMetadata Checked(MessageMetadata metadata) =>
            IsValidIdentity(metadata.MessageId, metadata.CorrelationId, metadata.CausationId)
                ? metadata : throw new InvalidOperationException("Invalid message identity in the current scope.");
    }
}
