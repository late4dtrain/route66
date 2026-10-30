using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

// RabbitMQ's events from this package, in the RabbitMQ range, 4000–4999; the README's Logging section lists every event.
internal static partial class RabbitMqSetupLog
{
    [LoggerMessage(EventId = 4030, EventName = "EventQueueNotBound", Level = LogLevel.Warning,
        Message = "Queue {QueueName} receives events but isn't bound to any exchange, so no events will reach it. Say where they're published with BoundTo(exchangeName, bindingKey) after its Receive<…>().From(…).")]
    public static partial void EventQueueNotBound(ILogger logger, string queueName);
}
