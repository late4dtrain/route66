using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Direct;

public class DirectQueryTransport : IQueryTransport
{
    private readonly HandlerRunner _handlerRunner;

    public DirectQueryTransport(HandlerRunner handlerRunner)
    {
        _handlerRunner = handlerRunner;
    }

    public Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        return _handlerRunner.RunQueryHandlerAsync<TQuery, TResult>(message, MessageMetadata.ForNewMessage(), cancellationToken);
    }
}
