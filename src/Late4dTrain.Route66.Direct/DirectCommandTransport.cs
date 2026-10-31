using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Direct;

public class DirectCommandTransport : ICommandTransport
{
    private readonly HandlerRunner _handlerRunner;
    private readonly DirectScheduler _scheduler;

    public DirectCommandTransport(HandlerRunner handlerRunner, DirectScheduler scheduler)
    {
        _handlerRunner = handlerRunner;
        _scheduler = scheduler;
    }

    public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return _handlerRunner.RunCommandHandlerAsync(message, MessageMetadata.ForNewMessage(), cancellationToken);
    }

    // The handler runs later, in the background, with a token that is cancelled at shutdown rather than cancellationToken.
    // The command joins the conversation it was scheduled from.
    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = MessageMetadata.ForNewMessage();
        var id = _scheduler.Schedule(deliverAt, typeof(TCommand), shutdownToken => _handlerRunner.RunCommandHandlerAsync(message, metadata, shutdownToken));

        return Task.FromResult(new ScheduledMessage(id, deliverAt));
    }

    // Withdraws the message if its handlers haven't started. Scheduled messages only live in this process.
    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        return Task.FromResult(_scheduler.Cancel(scheduledMessageId, typeof(TCommand)));
    }
}
