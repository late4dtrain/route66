using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Outbox;

internal static partial class OutboxLog
{
    [LoggerMessage(EventId = 6001, EventName = "OutboxDuplicate", Level = LogLevel.Information,
        Message = "Skipping ordinary handlers for committed outbox delivery {MessageId}.")]
    public static partial void Duplicate(ILogger logger, string messageId);

    [LoggerMessage(EventId = 6002, EventName = "OutboxDeliveryFailed", Level = LogLevel.Warning,
        Message = "Outbox batch {ReceiptId} remains pending after a dispatch failure.")]
    public static partial void DeliveryFailed(ILogger logger, Exception exception, string receiptId);

    [LoggerMessage(EventId = 6003, EventName = "OutboxSweepFailed", Level = LogLevel.Error,
        Message = "The outbox sweep failed. Pending work will be retried.")]
    public static partial void SweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 6004, EventName = "OutboxLeaseLost", Level = LogLevel.Warning,
        Message = "Stopped sending outbox batch {ReceiptId} because its lease or position changed.")]
    public static partial void LeaseLost(ILogger logger, string receiptId);

    [LoggerMessage(EventId = 6005, EventName = "OutboxTransactionCleanupFailed", Level = LogLevel.Error,
        Message = "Could not dispose the outbox transaction for {ReceiptId}.")]
    public static partial void CleanupFailed(ILogger logger, Exception exception, string receiptId);

    [LoggerMessage(EventId = 6006, EventName = "OutboxDelivered", Level = LogLevel.Debug,
        Message = "Delivered outbox batch {ReceiptId} with {MessageCount} messages.")]
    public static partial void Delivered(ILogger logger, string receiptId, int messageCount);
}
