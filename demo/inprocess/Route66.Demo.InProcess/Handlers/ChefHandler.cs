using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

// A second handler for DinnerReviewed: publishing an event runs all of its handlers.
public sealed class ChefHandler(ILogger<ChefHandler> logger) : IEventHandler<DinnerReviewed>
{
    public Task HandleAsync(IMessageContext<DinnerReviewed> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("The chef reads a {Stars}-star review: \"{Comment}\"", context.Message.Stars,
            context.Message.Comment);
        return Task.CompletedTask;
    }
}