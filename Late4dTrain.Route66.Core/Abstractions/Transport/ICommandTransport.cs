using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Transport;

public interface ICommandTransport
{
    Task SendAsync<T>(T message, CancellationToken cancellationToken = default) where T : ICommand;
}
