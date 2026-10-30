using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.Abstractions.Handlers;

// What a query handler receives. It can run other queries but not send, publish or schedule, because answering a
// query shouldn't change anything.
public interface IQueryContext<out TQuery> : IQueryRouter
{
    TQuery Query { get; }
    string MessageId { get; }
    string CorrelationId { get; }
    string? CausationId { get; }
}
