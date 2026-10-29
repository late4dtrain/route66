using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.Routing;

public class Route66Router : IRouter
{
    private readonly IReadOnlyDictionary<Type, ICommandTransport> _commandRoutes;
    private readonly IReadOnlyDictionary<Type, IEventTransport> _eventRoutes;
    private readonly IReadOnlyDictionary<Type, IQueryTransport> _queryRoutes;

    public Route66Router(
        IReadOnlyDictionary<Type, ICommandTransport> commandRoutes,
        IReadOnlyDictionary<Type, IEventTransport> eventRoutes,
        IReadOnlyDictionary<Type, IQueryTransport> queryRoutes)
    {
        _commandRoutes = commandRoutes;
        _eventRoutes = eventRoutes;
        _queryRoutes = queryRoutes;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var commandType = typeof(TCommand);
        if (_commandRoutes.TryGetValue(commandType, out var transport))
        {
            await transport.SendAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for command type {commandType.FullName}");
        }
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var eventType = typeof(TEvent);
        if (_eventRoutes.TryGetValue(eventType, out var transport))
        {
            await transport.PublishAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for event type {eventType.FullName}");
        }
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var queryType = typeof(TQuery);
        if (_queryRoutes.TryGetValue(queryType, out var transport))
        {
            return await transport.QueryAsync<TQuery, TResult>(message, cancellationToken);
        }

        throw new InvalidOperationException($"No route found for query type {queryType.FullName}");
    }
}
