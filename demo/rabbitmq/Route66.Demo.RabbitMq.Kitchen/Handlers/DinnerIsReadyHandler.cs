using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.RabbitMq.Contracts;

namespace Route66.Demo.RabbitMq.Kitchen.Handlers;

// The kitchen's own queue on dinner-events: every bound queue gets its own copy of each event.
public sealed class DinnerIsReadyHandler(ILogger<DinnerIsReadyHandler> logger) : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Dish} has gone out; clearing the station.", context.Message.Dish);
        return Task.CompletedTask;
    }
}