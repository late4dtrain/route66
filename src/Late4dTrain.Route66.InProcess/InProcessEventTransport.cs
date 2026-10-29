using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.InProcess;

public class InProcessEventTransport : IEventTransport
{
    private readonly Func<object, CancellationToken, Task> _invokeAll;

    public InProcessEventTransport(Func<object, CancellationToken, Task> invokeAll)
    {
        _invokeAll = invokeAll;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        await _invokeAll(message!, cancellationToken);
    }
}
