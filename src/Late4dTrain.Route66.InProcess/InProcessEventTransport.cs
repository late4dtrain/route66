using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess;

public class InProcessEventTransport : IEventTransport
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InProcessScheduler _scheduler;

    public InProcessEventTransport(IServiceScopeFactory scopeFactory, InProcessScheduler scheduler)
    {
        _scopeFactory = scopeFactory;
        _scheduler = scheduler;
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return DispatchAsync(message, MessageMetadata.ForNewMessage(), cancellationToken);
    }

    // The handlers run later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    // The event joins the conversation it was scheduled from.
    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = MessageMetadata.ForNewMessage();
        var id = _scheduler.Schedule(deliverAt, typeof(TEvent), shutdownToken => DispatchAsync(message, metadata, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TEvent)));
    }

    // Every handler gets the same context: it is one message. Messages they send continue its conversation.
    private async Task DispatchAsync<TEvent>(TEvent message, MessageMetadata metadata, CancellationToken cancellationToken) where TEvent : IEvent
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var messageScope = MessageScope.BeginHandling(metadata);
        var context = new MessageContext<TEvent>(message, metadata, scope.ServiceProvider.GetRequiredService<IRouter>());

        foreach (var handler in scope.ServiceProvider.GetServices<IEventHandler<TEvent>>())
        {
            await handler.HandleAsync(context, cancellationToken);
        }
    }
}
