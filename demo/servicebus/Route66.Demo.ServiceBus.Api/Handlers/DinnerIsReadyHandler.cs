using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Api.DataStores;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Api.Handlers;

// Receives the event from this API's subscription and updates the in-memory dinner board.
public sealed class DinnerIsReadyHandler(IDinnerDataStore dinners, ILogger<DinnerIsReadyHandler> logger)
    : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dinners.Ready(context.Message.DinnerId, context.Message.Version))
            logger.LogInformation("Order board applied {MessageId} for {Dish}.", context.MessageId, context.Message.Dish);
        return Task.CompletedTask;
    }
}
