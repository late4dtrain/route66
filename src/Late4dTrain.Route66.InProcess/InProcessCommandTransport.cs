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

    public InProcessCommandTransport(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Messages sent by the handler record this dispatch as their cause.
        using var context = MessageContext.Begin(Guid.NewGuid().ToString());
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand>>();

        await handler.HandleAsync(message, cancellationToken);
    }
}
