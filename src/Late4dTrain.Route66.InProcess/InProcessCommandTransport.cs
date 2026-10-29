using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.InProcess;

public class InProcessCommandTransport : ICommandTransport
{
    private readonly Func<object, CancellationToken, Task> _invoke;

    public InProcessCommandTransport(Func<object, CancellationToken, Task> invoke)
    {
        _invoke = invoke;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        await _invoke(message!, cancellationToken);
    }
}
