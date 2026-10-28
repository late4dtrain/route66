using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Transport;

public interface IQueryTransport : ITransport
{
    Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>;
}
