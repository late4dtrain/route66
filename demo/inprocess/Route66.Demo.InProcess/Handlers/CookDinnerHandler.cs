using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

// Starts cooking, and publishes DinnerCooked once the dish is done: a scheduled event.
public sealed class CookDinnerHandler(ILogger<CookDinnerHandler> logger) : ICommandHandler<CookDinner>
{
    private static readonly TimeSpan CookingTime = TimeSpan.FromSeconds(3);

    public async Task HandleAsync(IMessageContext<CookDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Cooking {Dish}; it'll be ready in {CookingTime}.", context.Message.Dish, CookingTime);

        await context.SchedulePublishAsync(new DinnerCooked(context.Message.DinnerId), CookingTime, cancellationToken);
    }
}
