using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Abstractions.Routers;

public interface IEventRouter
{
    Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default)
        where TEvent : IEvent;

    // Completes once the event is accepted for delivery at deliverAt, not when it has been handled.
    // A time in the past delivers it straight away.
    Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TEvent : IEvent;

    Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TEvent : IEvent;

    // Best effort, as for ICommandRouter.CancelScheduledSendAsync.
    Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TEvent : IEvent;
}
