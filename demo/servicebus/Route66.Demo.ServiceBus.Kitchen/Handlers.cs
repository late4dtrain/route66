using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Kitchen;

// Received from the order-dinner queue. Cooking takes a while, so DinnerIsReady is scheduled: Service Bus holds it and
// delivers it to the topic's subscriptions when it's due. It stays in the order's conversation.
public sealed class OrderDinnerHandler(ILogger<OrderDinnerHandler> logger) : ICommandHandler<OrderDinner>
{
    private static readonly TimeSpan CookingTime = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(IMessageContext<OrderDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Cooking {Dish} for {Guests}; ready in {CookingTime}.", context.Message.Dish, context.Message.Guests, CookingTime);

        await context.SchedulePublishAsync(new DinnerIsReady(context.Message.DinnerId, context.Message.Dish), CookingTime, cancellationToken);
    }
}

// Received from the chase-dinner queue, when the API's scheduled chase comes due.
public sealed class ChaseDinnerHandler(ILogger<ChaseDinnerHandler> logger) : ICommandHandler<ChaseDinner>
{
    public Task HandleAsync(IMessageContext<ChaseDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogWarning("The front of house is chasing dinner {DinnerId}.", context.Message.DinnerId);
        return Task.CompletedTask;
    }
}

// The kitchen's own subscription to dinner-events: every subscription gets its own copy of each event.
public sealed class DinnerIsReadyHandler(ILogger<DinnerIsReadyHandler> logger) : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Dish} has gone out; clearing the station.", context.Message.Dish);
        return Task.CompletedTask;
    }
}
