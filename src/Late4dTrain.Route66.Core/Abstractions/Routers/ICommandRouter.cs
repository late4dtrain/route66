using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Abstractions.Routers;

public interface ICommandRouter
{
    Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default)
        where TCommand : ICommand;

    // Completes once the command is accepted for delivery at deliverAt, not when it has been handled.
    // A time in the past delivers it straight away.
    Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TCommand : ICommand;

    Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TCommand : ICommand;

    // Best effort: true if the command was withdrawn before delivery; false if it was already delivered, isn't known,
    // or its transport can't withdraw scheduled messages. Handlers of scheduled messages should still check that
    // their work is still needed.
    Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TCommand : ICommand;
}
