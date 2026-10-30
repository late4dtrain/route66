using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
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

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Messages sent by the handler record this dispatch as their cause.
        using var context = MessageContext.Begin(Guid.NewGuid().ToString());

        foreach (var handler in scope.ServiceProvider.GetServices<IEventHandler<TEvent>>())
        {
            await handler.HandleAsync(message, cancellationToken);
        }
    }

    // The handler runs later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = _scheduler.Schedule(deliverAt, typeof(TEvent), shutdownToken => PublishAsync(message, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TEvent)));
    }
}
