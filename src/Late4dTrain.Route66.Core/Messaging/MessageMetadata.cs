using System.Security.Cryptography;
using System.Text;

namespace Late4dTrain.Route66.Messaging;

// Where one message sits in its conversation; sent as the CloudEvents id, correlationid and causationid.
public class MessageMetadata
{
    private readonly string? _source;
    private string? _handledKey;
    private string? _receiptId;

    public MessageMetadata(string messageId, string correlationId, string? causationId)
    {
        MessageId = messageId;
        CorrelationId = correlationId;
        CausationId = causationId;
    }

    public string MessageId { get; }
    public string CorrelationId { get; }
    public string? CausationId { get; }

    internal MessageMetadata(MessageEnvelope envelope)
        : this(envelope.Id, envelope.CorrelationId, envelope.CausationId)
    {
        _source = envelope.Source ?? string.Empty;
    }

    // Direct deliveries use the original ID. A broker ID is unique within its producer's source.
    internal bool IsBrokerDelivery => _source is not null;

    // Compute the key only when the receiver or a saga actually checks for a duplicate.
    internal string HandledKey => _source is null ? MessageId : _handledKey ??= BrokerKey(_source, MessageId);

    // Use the same identity convention for durable inbox and outbox receipts. Direct IDs
    // cannot collide with producer-scoped broker keys, even if the ID looks like a digest.
    internal string ReceiptId => _receiptId ??= Hash((IsBrokerDelivery ? "broker:" : "direct:") + HandledKey);

    internal static string ReceiptOwner(string source) => Hash(source);

    private static string BrokerKey(string source, string id)
    {
        // The length makes separators in either value unambiguous. A fixed-length digest keeps cache keys bounded.
        var identity = FormattableString.Invariant($"{source.Length}:{source}{id}");
        return Hash(identity);
    }

    private static string Hash(string value)
    {
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty);
    }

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
