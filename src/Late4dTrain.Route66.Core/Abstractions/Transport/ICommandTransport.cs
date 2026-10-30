using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Abstractions.Transport;

public interface ICommandTransport : ITransport
{
    Task SendAsync<T>(T message, CancellationToken cancellationToken = default) where T : ICommand;

    Task<ScheduledMessage> ScheduleSendAsync<T>(T message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default) where T : ICommand;

    // Returns false rather than throwing when the message can't be withdrawn.
    Task<bool> CancelScheduledSendAsync<T>(string scheduledMessageId, CancellationToken cancellationToken = default) where T : ICommand;
}
