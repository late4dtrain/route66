using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.RabbitMq.Api.DataStores;
using Route66.Demo.RabbitMq.Contracts;

namespace Route66.Demo.RabbitMq.Api.Handlers;

// Receives the event from the queue bound to dinner-events and updates the in-memory dinner board.
public sealed class DinnerIsReadyHandler(IDinnerDataStore dinners, ILogger<DinnerIsReadyHandler> logger)
    : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Dish} is ready: off to the table.", context.Message.Dish);
        dinners.Ready(context.Message.DinnerId);
        return Task.CompletedTask;
    }
}