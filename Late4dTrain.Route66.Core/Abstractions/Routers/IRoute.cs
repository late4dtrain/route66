using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Routers;

public interface IEventRouter
{
    Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default)
        where TEvent : IEvent;
}

public interface ICommandRouter
{
    Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default)
        where TCommand : ICommand;
}

public interface IQueryRouter
{
    Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>;
}

public interface IBrokeredRouter : ICommandRouter, IEventRouter
{

}

public interface IRouter : ICommandRouter, IEventRouter, IQueryRouter
{
}
