using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Handlers;

public interface ICommandHandler<in TCommand>
    where TCommand : ICommand
{
    Task HandleAsync(IMessageContext<TCommand> context, CancellationToken cancellationToken = default);
}
