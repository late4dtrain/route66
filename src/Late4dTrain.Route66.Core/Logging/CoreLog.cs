using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Logging;

// Event IDs 1000–1999. Each Route66 package has its own range; the README's Logging section lists every event.
internal static partial class CoreLog
{
    [LoggerMessage(EventId = 1001, EventName = "HandlingMessage", Level = LogLevel.Debug,
        Message = "Handling {MessageType} {MessageId}.")]
    public static partial void HandlingMessage(ILogger logger, string? messageType, string messageId);

    [LoggerMessage(EventId = 1002, EventName = "MessageHandled", Level = LogLevel.Debug,
        Message = "Handled {MessageType} {MessageId} in {ElapsedMilliseconds:0.0} ms.")]
    public static partial void MessageHandled(ILogger logger, string? messageType, string messageId, double elapsedMilliseconds);

    [LoggerMessage(EventId = 1003, EventName = "MessageAlreadyHandled", Level = LogLevel.Information,
        Message = "Skipping {MessageType} {MessageId}: this application has already handled it.")]
    public static partial void MessageAlreadyHandled(ILogger logger, string? messageType, string messageId);

    [LoggerMessage(EventId = 1004, EventName = "HandledMessageCheckFailed", Level = LogLevel.Warning,
        Message = "Couldn't find out whether {MessageType} {MessageId} was already handled; handling it.")]
    public static partial void HandledMessageCheckFailed(ILogger logger, Exception exception, string? messageType, string messageId);

    [LoggerMessage(EventId = 1005, EventName = "HandledMessageNotRemembered", Level = LogLevel.Warning,
        Message = "Handled {MessageType} {MessageId}, but couldn't remember it; a redelivery of it would be handled again.")]
    public static partial void HandledMessageNotRemembered(ILogger logger, Exception exception, string? messageType, string messageId);
}
