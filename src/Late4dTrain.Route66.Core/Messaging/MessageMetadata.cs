namespace Late4dTrain.Route66.Messaging;

// Where one message sits in its conversation; sent as the CloudEvents id, correlationid and causationid.
public class MessageMetadata
{
    private readonly string? _source;
    private DeliveryIdentity? _identity;

    public MessageMetadata(string messageId, string correlationId, string? causationId)
    {
        MessageId = messageId;
        CorrelationId = correlationId;
        CausationId = causationId;
    }

    public string MessageId { get; }
    public string CorrelationId { get; }
    public string? CausationId { get; }

    internal MessageMetadata(MessageEnvelope envelope, bool canDefer = false)
        : this(envelope.Id, envelope.CorrelationId, envelope.CausationId)
    {
        _source = envelope.Source ?? string.Empty;
        CanDefer = canDefer;
    }

    public bool IsBrokerDelivery => _source is not null;
    internal bool CanDefer { get; }
    public DeliveryIdentity Identity => _identity ??= new DeliveryIdentity(_source, MessageId);

    // For a message about to be sent. Inside a handler it continues the handled message's conversation and names that
    // message as its cause. Outside, it joins a conversation begun with MessageScope.BeginConversation, or starts its
    // own, with its id as the correlation id. Inside MessageScope.BeginSendingAs, it is the identity given there.
    public static MessageMetadata ForNewMessage()
    {
        var scope = MessageScope.Current;
        if (scope?.SendingAs is { } sendingAs)
        {
            return sendingAs;
        }

        var messageId = Guid.NewGuid().ToString();

        return new MessageMetadata(messageId, scope?.CorrelationId ?? messageId, scope?.MessageId);
    }
}
