using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Transport;

public interface IEventTransport
{
    Task PublishAsync(IEvent message, CancellationToken cancellationToken = default);
}
