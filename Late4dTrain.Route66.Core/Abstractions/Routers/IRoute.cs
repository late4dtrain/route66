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

public interface IRouter : ICommandRouter, IEventRouter
{
}
