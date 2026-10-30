using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

// Runs when the ServeDinner scheduled by POST /dinners/{id}/serve comes due.
public sealed class ServeDinnerHandler(ILogger<ServeDinnerHandler> logger) : ICommandHandler<ServeDinner>
{
    public async Task HandleAsync(IMessageContext<ServeDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Serving dinner {DinnerId}.", context.Message.DinnerId);

        await context.PublishAsync(new DinnerServed(context.Message.DinnerId), cancellationToken);
    }
}
