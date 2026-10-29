using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess;

public class InProcessQueryTransport : IQueryTransport
{
    private readonly IServiceScopeFactory _scopeFactory;

    public InProcessQueryTransport(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Messages sent by the handler record this dispatch as their cause.
        using var context = MessageContext.Begin(Guid.NewGuid().ToString());
        var handler = scope.ServiceProvider.GetRequiredService<IQueryHandler<TQuery, TResult>>();

        return await handler.HandleAsync(message, cancellationToken);
    }
}
