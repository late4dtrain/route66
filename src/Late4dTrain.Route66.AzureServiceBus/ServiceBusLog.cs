using System;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.AzureServiceBus;

// Event IDs 3000–3999. Each Route66 package has its own range; the README's Logging section lists every event.
internal static partial class ServiceBusLog
{
    [LoggerMessage(EventId = 3001, EventName = "CommandSent", Level = LogLevel.Debug,
        Message = "Sent {MessageType} {MessageId} to queue {QueueName}.")]
    public static partial void CommandSent(ILogger logger, string? messageType, string messageId, string queueName);

    [LoggerMessage(EventId = 3002, EventName = "EventPublished", Level = LogLevel.Debug,
        Message = "Published {MessageType} {MessageId} to topic {TopicName}.")]
    public static partial void EventPublished(ILogger logger, string? messageType, string messageId, string topicName);

    [LoggerMessage(EventId = 3003, EventName = "MessageScheduled", Level = LogLevel.Debug,
        Message = "Scheduled {MessageType} {MessageId} on {EntityPath} for {DeliverAt:O} as sequence number {SequenceNumber}.")]
    public static partial void MessageScheduled(ILogger logger, string? messageType, string messageId, string entityPath, DateTimeOffset deliverAt, long sequenceNumber);

    [LoggerMessage(EventId = 3004, EventName = "ScheduledMessageCancelled", Level = LogLevel.Debug,
        Message = "Cancelled the scheduled message with sequence number {SequenceNumber} on {EntityPath}.")]
    public static partial void ScheduledMessageCancelled(ILogger logger, long sequenceNumber, string entityPath);

    [LoggerMessage(EventId = 3005, EventName = "ScheduledMessageNotCancelled", Level = LogLevel.Debug,
        Message = "Didn't cancel scheduled message {ScheduledMessageId} on {EntityPath}: it was already enqueued or cancelled, or isn't a sequence number from there.")]
    public static partial void ScheduledMessageNotCancelled(ILogger logger, string scheduledMessageId, string entityPath);

    [LoggerMessage(EventId = 3006, EventName = "QuerySent", Level = LogLevel.Debug,
        Message = "Sent {MessageType} {MessageId} to queue {QueueName}; its answer comes back to {AnswerQueue}, session {SessionId}.")]
    public static partial void QuerySent(ILogger logger, string? messageType, string messageId, string queueName, string answerQueue, string sessionId);

    [LoggerMessage(EventId = 3007, EventName = "AnswerSent", Level = LogLevel.Debug,
        Message = "Sent the answer to {QueryMessageId} from {EntityPath} to {AnswerQueue}, session {SessionId}.")]
    public static partial void AnswerSent(ILogger logger, string queryMessageId, string entityPath, string answerQueue, string? sessionId);

    [LoggerMessage(EventId = 3010, EventName = "ReceivingStarted", Level = LogLevel.Information,
        Message = "Receiving from {EntityPath}.")]
    public static partial void ReceivingStarted(ILogger logger, string entityPath);

    [LoggerMessage(EventId = 3011, EventName = "ReceivingStopped", Level = LogLevel.Information,
        Message = "Stopped receiving from {EntityPath}.")]
    public static partial void ReceivingStopped(ILogger logger, string entityPath);

    [LoggerMessage(EventId = 3012, EventName = "MessageHandlingFailed", Level = LogLevel.Error,
        Message = "Handling message {MessageId} from {EntityPath} failed. Requesting abandonment.")]
    public static partial void MessageHandlingFailed(ILogger logger, Exception exception, string messageId, string entityPath);

    [LoggerMessage(EventId = 3013, EventName = "MessageDeadLettered", Level = LogLevel.Warning,
        Message = "Dead-lettered message {MessageId} from {EntityPath}. Reason {Reason}.")]
    public static partial void MessageDeadLettered(ILogger logger, string messageId, string entityPath, string? reason);

    [LoggerMessage(EventId = 3014, EventName = "ReceivingFailed", Level = LogLevel.Error,
        Message = "Receiving from {EntityPath} failed ({ErrorSource}).")]
    public static partial void ReceivingFailed(ILogger logger, Exception exception, string entityPath, string errorSource);

    [LoggerMessage(EventId = 3015, EventName = "AnswerNotSent", Level = LogLevel.Warning,
        Message = "Answered query {MessageId} from {EntityPath}, but it has no ReplyTo, so the answer can't be sent anywhere.")]
    public static partial void AnswerNotSent(ILogger logger, string messageId, string entityPath);

    [LoggerMessage(EventId = 3016, EventName = "ReceivingAnswersStarted", Level = LogLevel.Information,
        Message = "Receiving answers to queries from {AnswerQueue}, session {SessionId}.")]
    public static partial void ReceivingAnswersStarted(ILogger logger, string answerQueue, string sessionId);

    [LoggerMessage(EventId = 3017, EventName = "UnreadableAnswer", Level = LogLevel.Warning,
        Message = "Ignoring message {MessageId} that arrived on {AnswerQueue} as an answer: {Reason}")]
    public static partial void UnreadableAnswer(ILogger logger, string messageId, string answerQueue, string? reason);

    [LoggerMessage(EventId = 3018, EventName = "RejectionReplyFailed", Level = LogLevel.Warning,
        Message = "Could not send the failure reply for rejected message {MessageId} from {EntityPath}. The rejection still stands.")]
    public static partial void RejectionReplyFailed(ILogger logger, Exception exception, string messageId, string entityPath);

    [LoggerMessage(EventId = 3020, EventName = "QueueCreated", Level = LogLevel.Information,
        Message = "Created queue {QueueName}.")]
    public static partial void QueueCreated(ILogger logger, string queueName);

    [LoggerMessage(EventId = 3021, EventName = "TopicCreated", Level = LogLevel.Information,
        Message = "Created topic {TopicName}.")]
    public static partial void TopicCreated(ILogger logger, string topicName);

    [LoggerMessage(EventId = 3022, EventName = "SubscriptionCreated", Level = LogLevel.Information,
        Message = "Created subscription {SubscriptionName} on topic {TopicName}.")]
    public static partial void SubscriptionCreated(ILogger logger, string subscriptionName, string topicName);

    [LoggerMessage(EventId = 3023, EventName = "SubscriptionRuleAdded", Level = LogLevel.Information,
        Message = "Added a rule for {MessageType} to subscription {SubscriptionName} on topic {TopicName}.")]
    public static partial void SubscriptionRuleAdded(ILogger logger, string messageType, string subscriptionName, string topicName);

    [LoggerMessage(EventId = 3024, EventName = "AnswerQueueCreated", Level = LogLevel.Information,
        Message = "Created queue {QueueName}, with sessions, for answers to queries.")]
    public static partial void AnswerQueueCreated(ILogger logger, string queueName);
}
