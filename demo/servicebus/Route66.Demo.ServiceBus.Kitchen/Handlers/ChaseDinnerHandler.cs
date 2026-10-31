using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Kitchen.Handlers;

// Received from the chase-dinner queue, when the API's scheduled chase comes due.
public sealed class ChaseDinnerHandler(ILogger<ChaseDinnerHandler> logger) : ICommandHandler<ChaseDinner>
{
    public Task HandleAsync(IMessageContext<ChaseDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogWarning("The front of house is chasing dinner {DinnerId}.", context.Message.DinnerId);
        return Task.CompletedTask;
    }
}