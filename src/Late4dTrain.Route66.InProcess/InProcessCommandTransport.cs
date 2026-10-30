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

public class InProcessCommandTransport : ICommandTransport
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InProcessScheduler _scheduler;

    public InProcessCommandTransport(IServiceScopeFactory scopeFactory, InProcessScheduler scheduler)
    {
        _scopeFactory = scopeFactory;
        _scheduler = scheduler;
    }

    public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return DispatchAsync(message, MessageMetadata.ForNewMessage(), cancellationToken);
    }

    // The handler runs later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    // The command joins the conversation it was scheduled from.
    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = MessageMetadata.ForNewMessage();
        var id = _scheduler.Schedule(deliverAt, typeof(TCommand), shutdownToken => DispatchAsync(message, metadata, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TCommand)));
    }

    // Messages sent while the handler runs continue this command's conversation, through any router.
    private async Task DispatchAsync<TCommand>(TCommand message, MessageMetadata metadata, CancellationToken cancellationToken) where TCommand : ICommand
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var messageScope = MessageScope.BeginHandling(metadata);
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand>>();
        var context = new MessageContext<TCommand>(message, metadata, scope.ServiceProvider.GetRequiredService<IRouter>());

        await handler.HandleAsync(context, cancellationToken);
    }
}
