using System.Collections;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Logging;

// The logging scope around a message's handlers, so that everything logged while they run, by Route66 or by the
// handlers themselves, carries the message's identity. Never the message itself: it may hold personal data.
internal sealed class MessageLogScope : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly string _messageType;
    private readonly MessageMetadata _metadata;

    public MessageLogScope(Type messageType, MessageMetadata metadata)
    {
        _messageType = messageType.FullName ?? messageType.Name;
        _metadata = metadata;
    }

    public int Count => 4;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new KeyValuePair<string, object?>("MessageType", _messageType),
        1 => new KeyValuePair<string, object?>("MessageId", _metadata.MessageId),
        2 => new KeyValuePair<string, object?>("CorrelationId", _metadata.CorrelationId),
        3 => new KeyValuePair<string, object?>("CausationId", _metadata.CausationId),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var index = 0; index < Count; index++)
        {
            yield return this[index];
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    // How text-based providers, such as the console with scopes on, show it.
    public override string ToString()
    {
        return _metadata.CausationId is null
            ? $"MessageType:{_messageType} MessageId:{_metadata.MessageId} CorrelationId:{_metadata.CorrelationId}"
            : $"MessageType:{_messageType} MessageId:{_metadata.MessageId} CorrelationId:{_metadata.CorrelationId} CausationId:{_metadata.CausationId}";
    }
}
