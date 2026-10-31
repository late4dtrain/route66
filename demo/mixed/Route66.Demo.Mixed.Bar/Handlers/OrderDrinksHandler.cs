using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.Mixed.Bar.DataStores;
using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Bar.Handlers;

// Pours the drinks, and publishes DrinksAreReady once they're poured: the quorum queues bound to bar-events hold it
// until then.
public sealed class OrderDrinksHandler(IBarDataStore tally, ILogger<OrderDrinksHandler> logger)
    : ICommandHandler<OrderDrinks>
{
    private static readonly TimeSpan PouringTime = TimeSpan.FromSeconds(2);

    public async Task HandleAsync(IMessageContext<OrderDrinks> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Pouring {Drink}; ready in {PouringTime}.", context.Message.Drink, PouringTime);
        tally.Poured(context.Message.Drink);

        await context.SchedulePublishAsync(new DrinksAreReady(context.Message.OrderId, context.Message.Drink),
            PouringTime, cancellationToken);
    }
}