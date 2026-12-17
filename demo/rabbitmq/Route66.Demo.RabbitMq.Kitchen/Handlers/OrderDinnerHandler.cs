using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Messaging;
using Route66.Demo.RabbitMq.Contracts;

namespace Route66.Demo.RabbitMq.Kitchen.Handlers;

// Received from the order-dinner queue. Cooking takes a while, so DinnerIsReady is scheduled: each quorum queue bound to
// dinner-events holds its copy until it's due. It stays in the order's conversation.
public sealed class OrderDinnerHandler(ILogger<OrderDinnerHandler> logger) : ICommandHandler<OrderDinner>
{
    private static readonly TimeSpan CookingTime = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(IMessageContext<OrderDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Cooking {Dish} for {Guests}; ready in {CookingTime}.", context.Message.Dish,
            context.Message.Guests, CookingTime);

        var ready = new DinnerIsReady(context.Message.DinnerId, context.Message.Dish);
        var stream = ready.DinnerId.ToString("N");
        using var attributes = MessageScope.BeginEvent(new EventMetadata(
            subject: "dinners/" + stream, streamKey: stream, sequence: ready.Version));
        await context.SchedulePublishAsync(ready, CookingTime, cancellationToken);
    }
}
