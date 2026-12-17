using System;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.RabbitMq;

// Event IDs 4000–4999. Each Route66 package has its own range; the README's Logging section lists every event.
internal static partial class RabbitMqLog
{
    [LoggerMessage(EventId = 4001, EventName = "CommandSent", Level = LogLevel.Debug,
        Message = "Sent {MessageType} {MessageId} to queue {QueueName}.")]
    public static partial void CommandSent(ILogger logger, string? messageType, string messageId, string queueName);

    [LoggerMessage(EventId = 4002, EventName = "EventPublished", Level = LogLevel.Debug,
        Message = "Published {MessageType} {MessageId} to exchange {ExchangeName} with routing key {RoutingKey}.")]
    public static partial void EventPublished(ILogger logger, string? messageType, string messageId, string exchangeName, string routingKey);

    [LoggerMessage(EventId = 4003, EventName = "CommandScheduled", Level = LogLevel.Debug,
        Message = "Scheduled {MessageType} {MessageId} on queue {QueueName} for {DeliverAt:O}.")]
    public static partial void CommandScheduled(ILogger logger, string? messageType, string messageId, string queueName, DateTimeOffset deliverAt);

    [LoggerMessage(EventId = 4004, EventName = "EventScheduled", Level = LogLevel.Debug,
        Message = "Scheduled {MessageType} {MessageId} for {DeliverAt:O}, published to exchange {ExchangeName} with routing key {RoutingKey}.")]
    public static partial void EventScheduled(ILogger logger, string? messageType, string messageId, string exchangeName, string routingKey, DateTimeOffset deliverAt);

    [LoggerMessage(EventId = 4005, EventName = "ScheduledMessageNotCancelled", Level = LogLevel.Debug,
        Message = "Didn't cancel scheduled message {ScheduledMessageId}: quorum queues can't withdraw a waiting message, so it will still be delivered.")]
    public static partial void ScheduledMessageNotCancelled(ILogger logger, string scheduledMessageId);

    [LoggerMessage(EventId = 4006, EventName = "QuerySent", Level = LogLevel.Debug,
        Message = "Sent {MessageType} {MessageId} to queue {QueueName}; its answer comes back by direct reply-to.")]
    public static partial void QuerySent(ILogger logger, string? messageType, string messageId, string queueName);

    [LoggerMessage(EventId = 4007, EventName = "AnswerSent", Level = LogLevel.Debug,
        Message = "Sent the answer to {QueryMessageId} from queue {QueueName} to {ReplyTo}.")]
    public static partial void AnswerSent(ILogger logger, string queryMessageId, string queueName, string replyTo);

    [LoggerMessage(EventId = 4010, EventName = "ReceivingStarted", Level = LogLevel.Information,
        Message = "Receiving from queue {QueueName}.")]
    public static partial void ReceivingStarted(ILogger logger, string queueName);

    [LoggerMessage(EventId = 4011, EventName = "ReceivingStopped", Level = LogLevel.Information,
        Message = "Stopped receiving from queue {QueueName}.")]
    public static partial void ReceivingStopped(ILogger logger, string queueName);

    [LoggerMessage(EventId = 4012, EventName = "MessageHandlingFailed", Level = LogLevel.Error,
        Message = "Handling message {MessageId} from queue {QueueName} failed. Requesting requeue.")]
    public static partial void MessageHandlingFailed(ILogger logger, Exception exception, string? messageId, string queueName);

    [LoggerMessage(EventId = 4013, EventName = "MessageRejected", Level = LogLevel.Warning,
        Message = "Rejected message {MessageId} from queue {QueueName} without requeue. Reason {Reason}.")]
    public static partial void MessageRejected(ILogger logger, string? messageId, string queueName, string? reason);

    [LoggerMessage(EventId = 4014, EventName = "AnswerNotSent", Level = LogLevel.Warning,
        Message = "Answered query {MessageId} from queue {QueueName}, but it has no reply_to, so the answer can't be sent anywhere.")]
    public static partial void AnswerNotSent(ILogger logger, string? messageId, string queueName);

    [LoggerMessage(EventId = 4015, EventName = "UnreadableAnswer", Level = LogLevel.Warning,
        Message = "Ignoring message {MessageId} that arrived as an answer: {Reason}")]
    public static partial void UnreadableAnswer(ILogger logger, string? messageId, string? reason);

    [LoggerMessage(EventId = 4016, EventName = "RejectionReplyFailed", Level = LogLevel.Warning,
        Message = "Could not send the failure reply for rejected message {MessageId} from {QueueName}. The rejection still stands.")]
    public static partial void RejectionReplyFailed(ILogger logger, Exception exception, string? messageId, string queueName);

    [LoggerMessage(EventId = 4017, EventName = "ReceiverRecoveryFailed", Level = LogLevel.Warning,
        Message = "Consumer recovery attempt {Attempt} failed for queue {QueueName}. Retrying.")]
    public static partial void ReceiverRecoveryFailed(ILogger logger, Exception exception, string queueName, int attempt);

    [LoggerMessage(EventId = 4018, EventName = "ReceiverFaulted", Level = LogLevel.Error,
        Message = "Consumer supervision failed for queue {QueueName}. Inspect the receiver snapshot.")]
    public static partial void ReceiverFaulted(ILogger logger, Exception exception, string queueName);

    [LoggerMessage(EventId = 4020, EventName = "QueueCreated", Level = LogLevel.Information,
        Message = "Created queue {QueueName}, dead-lettering to {DeadLetterQueueName}.")]
    public static partial void QueueCreated(ILogger logger, string queueName, string deadLetterQueueName);

    [LoggerMessage(EventId = 4021, EventName = "ExchangeCreated", Level = LogLevel.Information,
        Message = "Created exchange {ExchangeName}.")]
    public static partial void ExchangeCreated(ILogger logger, string exchangeName);

    [LoggerMessage(EventId = 4022, EventName = "BindingCreated", Level = LogLevel.Debug,
        Message = "Bound queue {QueueName} to exchange {ExchangeName} with binding key {BindingKey}.")]
    public static partial void BindingCreated(ILogger logger, string queueName, string exchangeName, string bindingKey);
}
