using System;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Event IDs 5000–5999. Each Route66 package has its own range; the README's Logging section lists every event.
internal static partial class SagaLog
{
    [LoggerMessage(EventId = 5001, EventName = "SagaStarted", Level = LogLevel.Debug,
        Message = "Started the {SagaName} saga with key {SagaKey} for {MessageType} {MessageId}.")]
    public static partial void SagaStarted(ILogger logger, string sagaName, string sagaKey, string? messageType, string messageId);

    [LoggerMessage(EventId = 5002, EventName = "SagaFinished", Level = LogLevel.Debug,
        Message = "The {SagaName} saga with key {SagaKey} finished with {MessageType} {MessageId}.")]
    public static partial void SagaFinished(ILogger logger, string sagaName, string sagaKey, string? messageType, string messageId);

    [LoggerMessage(EventId = 5007, EventName = "SagaCancelled", Level = LogLevel.Debug,
        Message = "The {SagaName} saga with key {SagaKey} was cancelled with {MessageType} {MessageId}.")]
    public static partial void SagaCancelled(ILogger logger, string sagaName, string sagaKey, string? messageType, string messageId);

    [LoggerMessage(EventId = 5008, EventName = "SagaInstanceChanged", Level = LogLevel.Information,
        Message = "Skipping retry of {MessageId} because the original {SagaName} saga with key {SagaKey} is no longer running.")]
    public static partial void SagaInstanceChanged(ILogger logger, string sagaName, string sagaKey, string messageId);

    [LoggerMessage(EventId = 5003, EventName = "MessageAlreadyHandled", Level = LogLevel.Information,
        Message = "Ignoring {MessageType} {MessageId}: the {SagaName} saga with key {SagaKey} has already handled it.")]
    public static partial void MessageAlreadyHandled(ILogger logger, string? messageType, string messageId, string sagaName, string sagaKey);

    [LoggerMessage(EventId = 5004, EventName = "NoSagaRunning", Level = LogLevel.Information,
        Message = "Ignoring {MessageType} {MessageId}: no {SagaName} saga with key {SagaKey} is running.")]
    public static partial void NoSagaRunning(ILogger logger, string? messageType, string messageId, string sagaName, string sagaKey);

    [LoggerMessage(EventId = 5005, EventName = "SagaChangedMeanwhile", Level = LogLevel.Debug,
        Message = "The {SagaName} saga with key {SagaKey} changed while handling {MessageId}; handling it again (attempt {Attempt}).")]
    public static partial void SagaChangedMeanwhile(ILogger logger, string sagaName, string sagaKey, string messageId, int attempt);

    [LoggerMessage(EventId = 5006, EventName = "StepMessagesNotSent", Level = LogLevel.Warning,
        Message = "The {SagaName} saga with key {SagaKey} saved its step for {MessageId}, but sending its messages failed; they are stored with the saga and will be sent again.")]
    public static partial void StepMessagesNotSent(ILogger logger, Exception exception, string sagaName, string sagaKey, string messageId);

    [LoggerMessage(EventId = 5010, EventName = "UnsentMessagesResent", Level = LogLevel.Information,
        Message = "Sent the unsent messages of the {SagaName} saga with key {SagaKey}.")]
    public static partial void UnsentMessagesResent(ILogger logger, string sagaName, string sagaKey);

    [LoggerMessage(EventId = 5011, EventName = "ResendingFailed", Level = LogLevel.Warning,
        Message = "Sending the unsent messages of the {SagaName} saga with key {SagaKey} failed; trying again later.")]
    public static partial void ResendingFailed(ILogger logger, Exception exception, string sagaName, string sagaKey);

    [LoggerMessage(EventId = 5013, EventName = "MaintenanceFailed", Level = LogLevel.Warning,
        Message = "Deadline or completion marker maintenance failed for the {SagaName} saga with key {SagaKey}.")]
    public static partial void MaintenanceFailed(ILogger logger, Exception exception, string sagaName, string sagaKey);

    [LoggerMessage(EventId = 5014, EventName = "DeadlineQuarantined", Level = LogLevel.Warning,
        Message = "Quarantined deadline {DeadlineName} of the {SagaName} saga with key {SagaKey} after {Attempts} attempts ({ReasonCode}).")]
    public static partial void DeadlineQuarantined(ILogger logger, string sagaName, string sagaKey,
        string deadlineName, int attempts, string reasonCode);
}
