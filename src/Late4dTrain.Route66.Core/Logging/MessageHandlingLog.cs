using System.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Logging;

// Logs one message's handling: the message's scope for as long as this lives, and when its handlers start and finish.
// A handler's exception isn't logged here: it goes to whoever sent or received the message, which logs it if it can't
// pass it on.
internal sealed class MessageHandlingLog : IDisposable
{
    private readonly ILogger _logger;
    private readonly Type _messageType;
    private readonly MessageMetadata _metadata;
    private readonly IDisposable? _scope;
    private readonly long _startedAt;

    public MessageHandlingLog(ILogger logger, Type messageType, MessageMetadata metadata)
    {
        _logger = logger;
        _messageType = messageType;
        _metadata = metadata;
        _scope = logger.BeginScope(new MessageLogScope(messageType, metadata));
        _startedAt = Stopwatch.GetTimestamp();
        CoreLog.HandlingMessage(logger, messageType.FullName, metadata.MessageId);
    }

    public void Handled()
    {
        var elapsedMilliseconds = (Stopwatch.GetTimestamp() - _startedAt) * 1000.0 / Stopwatch.Frequency;
        CoreLog.MessageHandled(_logger, _messageType.FullName, _metadata.MessageId, elapsedMilliseconds);
    }

    public void Dispose()
    {
        _scope?.Dispose();
    }
}
