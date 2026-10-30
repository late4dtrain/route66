using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.InProcess;

public class InProcessEventTransport : IEventTransport
{
    private readonly HandlerRunner _handlerRunner;
    private readonly InProcessScheduler _scheduler;

    public InProcessEventTransport(HandlerRunner handlerRunner, InProcessScheduler scheduler)
    {
        _handlerRunner = handlerRunner;
        _scheduler = scheduler;
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return _handlerRunner.RunEventHandlersAsync(message, MessageMetadata.ForNewMessage(), cancellationToken);
    }

    // The handlers run later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    // The event joins the conversation it was scheduled from.
    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = MessageMetadata.ForNewMessage();
        var id = _scheduler.Schedule(deliverAt, typeof(TEvent), shutdownToken => _handlerRunner.RunEventHandlersAsync(message, metadata, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TEvent)));
    }
}
