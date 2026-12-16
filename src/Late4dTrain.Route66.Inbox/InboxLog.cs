using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Inbox;

internal static partial class InboxLog
{
    [LoggerMessage(EventId = 7001, EventName = "InboxDuplicate", Level = LogLevel.Information,
        Message = "Skipping ordinary handlers for committed inbox delivery {MessageType} {MessageId}.")]
    public static partial void Duplicate(ILogger logger, string? messageType, string messageId);

    [LoggerMessage(EventId = 7002, EventName = "InboxCommitted", Level = LogLevel.Debug,
        Message = "Committed inbox delivery {MessageType} {MessageId}.")]
    public static partial void Committed(ILogger logger, string? messageType, string messageId);

    [LoggerMessage(EventId = 7003, EventName = "InboxPurged", Level = LogLevel.Debug,
        Message = "Removed {ReceiptCount} expired inbox receipts.")]
    public static partial void Purged(ILogger logger, int receiptCount);

    [LoggerMessage(EventId = 7004, EventName = "InboxPurgeFailed", Level = LogLevel.Error,
        Message = "Could not remove expired inbox receipts. Cleanup will retry at the next interval.")]
    public static partial void PurgeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7005, EventName = "InboxTransactionCleanupFailed", Level = LogLevel.Error,
        Message = "Could not dispose the inbox transaction for {MessageId}.")]
    public static partial void CleanupFailed(ILogger logger, Exception exception, string messageId);
}
