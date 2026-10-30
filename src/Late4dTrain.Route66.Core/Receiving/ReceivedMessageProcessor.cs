using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Logging;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.Receiving;

// The transport-independent half of receiving: turns a CloudEvent read from a broker back into a message and runs its
// handlers, with the message's own id, correlation id and causation id. The broker half reads the envelope and settles
// the message by the result. With an IHandledMessageStore, a message this application has already handled is skipped, and
// settled as handled.
public class ReceivedMessageProcessor
{
    private const string AlreadyHandled = "already_handled";

    private readonly IReadOnlyDictionary<string, Type> _messageTypes;
    private readonly IMessageSerializer _serializer;
    private readonly HandlerRunner _handlerRunner;
    private readonly IHandledMessageStore? _handledMessages;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;

    // messageTypes maps each type name accepted here to its .NET type.
    public ReceivedMessageProcessor(
        IReadOnlyDictionary<string, Type> messageTypes,
        IMessageSerializer serializer,
        HandlerRunner handlerRunner,
        IHandledMessageStore? handledMessages = null,
        ILogger<ReceivedMessageProcessor>? logger = null,
        Route66Metrics? metrics = null)
    {
        _messageTypes = messageTypes;
        _serializer = serializer;
        _handlerRunner = handlerRunner;
        _handledMessages = handledMessages;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _metrics = metrics ?? Route66Metrics.Shared;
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

        if (await WasHandledAsync(envelope.Id, messageType, cancellationToken))
        {
            CoreLog.MessageAlreadyHandled(_logger, messageType.FullName, envelope.Id);
            _metrics.SkippedMessages.Add(1, new TagList { { "route66.message.type", messageType.FullName }, { "route66.skip_reason", AlreadyHandled } });
            Activity.Current?.SetTag("route66.skip_reason", AlreadyHandled);
            return ReceiveResult.Handled;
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
        await RememberAsync(envelope.Id, messageType, cancellationToken);

        return ReceiveResult.Handled;
    }

    // A store that can't be reached doesn't stop messages being handled: the message is handled, as it would be without one.
    private async Task<bool> WasHandledAsync(string messageId, Type messageType, CancellationToken cancellationToken)
    {
        if (_handledMessages is null)
        {
            return false;
        }

        try
        {
            return await _handledMessages.WasHandledAsync(messageId, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.HandledMessageCheckFailed(_logger, exception, messageType.FullName, messageId);
            return false;
        }
    }

    // The handlers have succeeded, so the message is settled as handled whether or not it could be remembered.
    private async Task RememberAsync(string messageId, Type messageType, CancellationToken cancellationToken)
    {
        if (_handledMessages is null)
        {
            return;
        }

        try
        {
            await _handledMessages.RememberAsync(messageId, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            CoreLog.HandledMessageNotRemembered(_logger, exception, messageType.FullName, messageId);
        }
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
