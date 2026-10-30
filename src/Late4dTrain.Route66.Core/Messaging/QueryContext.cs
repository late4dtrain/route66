using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.Messaging;

// Transports create one per query they dispatch; see MessageContext for how its queries continue the conversation.
public class QueryContext<TQuery> : IQueryContext<TQuery>
{
    private readonly MessageMetadata _metadata;
    private readonly IQueryRouter _router;

    public QueryContext(TQuery query, MessageMetadata metadata, IQueryRouter router)
    {
        Query = query;
        _metadata = metadata;
        _router = router;
    }

    public TQuery Query { get; }
    public string MessageId => _metadata.MessageId;
    public string CorrelationId => _metadata.CorrelationId;
    public string? CausationId => _metadata.CausationId;

    public async Task<TResult> QueryAsync<TOtherQuery, TResult>(TOtherQuery message, CancellationToken cancellationToken = default)
        where TOtherQuery : IQuery<TResult>
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.QueryAsync<TOtherQuery, TResult>(message, cancellationToken);
        }
    }
}
