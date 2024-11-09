namespace Late4dTrain.Route66.Abstractions.Handlers;

public interface IEventHandler<in TEvent>
{
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default);
} 
