using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Transport;

public interface ICommandTransport
{
    Task SendAsync(ICommand message, CancellationToken cancellationToken = default);
}
