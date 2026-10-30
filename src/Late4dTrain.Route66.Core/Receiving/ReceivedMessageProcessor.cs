using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Receiving;

// The transport-independent half of receiving: turns a CloudEvent read from a broker back into a message and runs its
// handlers, with the message's own id, correlation id and causation id. The broker half reads the envelope and settles
// the message by the result.
public class ReceivedMessageProcessor
{
    private readonly IReadOnlyDictionary<string, Type> _messageTypes;
    private readonly IMessageSerializer _serializer;
    private readonly HandlerRunner _handlerRunner;

    // messageTypes maps each type name accepted here to its .NET type.
    public ReceivedMessageProcessor(IReadOnlyDictionary<string, Type> messageTypes, IMessageSerializer serializer, HandlerRunner handlerRunner)
    {
        _messageTypes = messageTypes;
        _serializer = serializer;
        _handlerRunner = handlerRunner;
    }

    // Rejects a message it can never handle. Throws when a handler throws, so the broker can deliver it again.
    public async Task<ReceiveResult> ProcessAsync(MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (!_messageTypes.TryGetValue(envelope.Type, out var messageType))
        {
            return ReceiveResult.Rejected($"No message type is received here under the name \"{envelope.Type}\".");
        }

        if (!IsSameMediaType(envelope.DataContentType, _serializer.ContentType))
        {
            return ReceiveResult.Rejected($"The content type \"{envelope.DataContentType}\" can't be read here; expected \"{_serializer.ContentType}\".");
        }

        object message;
        try
        {
            message = await _serializer.DeserializeAsync(envelope.Data, messageType, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ReceiveResult.Rejected($"The data couldn't be read as {messageType.FullName}: {exception.Message}");
        }

        await _handlerRunner.RunAsync(message, new MessageMetadata(envelope.Id, envelope.CorrelationId, envelope.CausationId), cancellationToken);

        return ReceiveResult.Handled;
    }

    // "application/json; charset=utf-8" is still application/json. A message without a content type is assumed to match.
    private static bool IsSameMediaType(string contentType, string expectedContentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return true;
        }

        var mediaType = contentType.Split(';')[0].Trim();
        var expectedMediaType = expectedContentType.Split(';')[0].Trim();

        return string.Equals(mediaType, expectedMediaType, StringComparison.OrdinalIgnoreCase);
    }
}
