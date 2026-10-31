using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Kitchen.Handlers;

// The kitchen's own subscription to dinner-events: every subscription gets its own copy of each event.
public sealed class DinnerIsReadyHandler(ILogger<DinnerIsReadyHandler> logger) : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Dish} has gone out; clearing the station.", context.Message.Dish);
        return Task.CompletedTask;
    }
}