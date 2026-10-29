using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.InProcess;

public class InProcessQueryTransport : IQueryTransport
{
    private readonly Func<object, CancellationToken, Task<object?>> _invoke;

    public InProcessQueryTransport(Func<object, CancellationToken, Task<object?>> invoke)
    {
        _invoke = invoke;
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var result = await _invoke(message!, cancellationToken);

        if (result is TResult typedResult)
        {
            return typedResult;
        }

        throw new InvalidOperationException($"Query invocation did not return {typeof(TResult).FullName}.");
    }
}
