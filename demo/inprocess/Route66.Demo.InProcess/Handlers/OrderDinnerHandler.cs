using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.Handlers;

// Takes the order and announces it. Everything published through the context continues this message's conversation.
public sealed class OrderDinnerHandler(ILogger<OrderDinnerHandler> logger) : ICommandHandler<OrderDinner>
{
    public async Task HandleAsync(IMessageContext<OrderDinner> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Taking an order for {Dish}, for {Guests}.", context.Message.Dish,
            context.Message.Guests);

        await context.PublishAsync(
            new DinnerOrdered(context.Message.DinnerId, context.Message.Dish, context.Message.Guests),
            cancellationToken);
    }
}