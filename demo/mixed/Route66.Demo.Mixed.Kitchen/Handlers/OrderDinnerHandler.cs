using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Kitchen.DataStores;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Kitchen.Handlers;

// Cooks the dinner, and publishes DinnerIsReady once it's done: Service Bus holds it until then.
public sealed class OrderDinnerHandler(ILarderDataStore larder, ILogger<OrderDinnerHandler> logger)
    : ICommandHandler<OrderDinner>
{
    private static readonly TimeSpan CookingTime = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(IMessageContext<OrderDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Cooking {Dish}; ready in {CookingTime}.", context.Message.Dish, CookingTime);
        larder.Use(context.Message.Dish);

        await context.SchedulePublishAsync(new DinnerIsReady(context.Message.OrderId, context.Message.Dish),
            CookingTime, cancellationToken);
    }
}