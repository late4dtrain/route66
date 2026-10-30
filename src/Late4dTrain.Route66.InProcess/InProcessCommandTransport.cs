using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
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

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Messages sent by the handler record this dispatch as their cause.
        using var context = MessageContext.Begin(Guid.NewGuid().ToString());
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand>>();

        await handler.HandleAsync(message, cancellationToken);
    }

    // The handler runs later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = _scheduler.Schedule(deliverAt, typeof(TCommand), shutdownToken => SendAsync(message, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TCommand)));
    }
}
