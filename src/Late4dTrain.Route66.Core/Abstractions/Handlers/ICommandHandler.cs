namespace Late4dTrain.Route66.Abstractions.Handlers;

public interface ICommandHandler<in TCommand, TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
} 
