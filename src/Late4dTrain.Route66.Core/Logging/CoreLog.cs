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

    [LoggerMessage(EventId = 1006, EventName = "QueryAnswerFailed", Level = LogLevel.Error,
        Message = "Answering {MessageType} {MessageId} failed; sending the failure back to the application that asked.")]
    public static partial void QueryAnswerFailed(ILogger logger, Exception exception, string? messageType, string messageId);

    [LoggerMessage(EventId = 1007, EventName = "QueryAnswered", Level = LogLevel.Debug,
        Message = "Got the answer to {MessageType} {MessageId} in {ElapsedMilliseconds:0.0} ms.")]
    public static partial void QueryAnswered(ILogger logger, string? messageType, string messageId, double elapsedMilliseconds);

    [LoggerMessage(EventId = 1008, EventName = "AnswerNotExpected", Level = LogLevel.Debug,
        Message = "Ignoring {AnswerType} {MessageId}: no query is waiting for an answer to {QueryMessageId}; it may have timed out.")]
    public static partial void AnswerNotExpected(ILogger logger, string answerType, string messageId, string? queryMessageId);

    [LoggerMessage(EventId = 1009, EventName = "RejectionReplyCreationFailed", Level = LogLevel.Warning,
        Message = "Could not create a failure reply for rejected message {MessageId}. The rejection still stands.")]
    public static partial void RejectionReplyCreationFailed(ILogger logger, Exception exception, string messageId);

    [LoggerMessage(EventId = 1010, EventName = "HandlerRetryScheduled", Level = LogLevel.Warning,
        Message = "Retrying {MessageType} {MessageId} in {Delay}. Retry {RetryNumber} of {MaxRetries}.")]
    public static partial void HandlerRetryScheduled(ILogger logger, Exception exception, string? messageType, string messageId, TimeSpan delay, int retryNumber, int maxRetries);

    [LoggerMessage(EventId = 1011, EventName = "HandlerRetriesStopped", Level = LogLevel.Warning,
        Message = "Stopped handling {MessageType} {MessageId} after {RetryCount} retries. Outcome {Outcome}.")]
    public static partial void HandlerRetriesStopped(ILogger logger, Exception exception, string? messageType, string messageId, int retryCount, string outcome);

    [LoggerMessage(EventId = 1012, EventName = "RetryClassificationFailed", Level = LogLevel.Error,
        Message = "The retry predicate failed for {MessageId}. Treating the original failure as permanent.")]
    public static partial void RetryClassificationFailed(ILogger logger, Exception exception, string messageId);

    [LoggerMessage(EventId = 1013, EventName = "HandlerScopeDisposalFailed", Level = LogLevel.Error,
        Message = "Disposing the handler scope for {MessageId} also failed. Preserving the original handler error.")]
    public static partial void HandlerScopeDisposalFailed(ILogger logger, Exception exception, string messageId);
}
