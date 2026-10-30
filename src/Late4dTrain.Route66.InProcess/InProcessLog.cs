using System;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.InProcess;

// Event IDs 2000–2999. Each Route66 package has its own range; the README's Logging section lists every event.
internal static partial class InProcessLog
{
    [LoggerMessage(EventId = 2001, EventName = "MessageScheduled", Level = LogLevel.Debug,
        Message = "Scheduled {MessageType} for {DeliverAt:O} as {ScheduledMessageId}.")]
    public static partial void MessageScheduled(ILogger logger, string? messageType, DateTimeOffset deliverAt, string scheduledMessageId);

    [LoggerMessage(EventId = 2002, EventName = "ScheduledMessageCancelled", Level = LogLevel.Debug,
        Message = "Cancelled the scheduled {MessageType} {ScheduledMessageId}.")]
    public static partial void ScheduledMessageCancelled(ILogger logger, string? messageType, string scheduledMessageId);

    [LoggerMessage(EventId = 2003, EventName = "ScheduledMessageFailed", Level = LogLevel.Error,
        Message = "Handling the scheduled in-process message {MessageType} {ScheduledMessageId} failed.")]
    public static partial void ScheduledMessageFailed(ILogger logger, Exception exception, string? messageType, string scheduledMessageId);

    [LoggerMessage(EventId = 2004, EventName = "ScheduledMessagesDropped", Level = LogLevel.Warning,
        Message = "Dropped {Count} scheduled in-process messages that were still waiting at shutdown.")]
    public static partial void ScheduledMessagesDropped(ILogger logger, int count);
}
