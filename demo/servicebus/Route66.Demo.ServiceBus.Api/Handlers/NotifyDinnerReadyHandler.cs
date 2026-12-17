using Late4dTrain.Route66.Abstractions.Handlers;
using Route66.Demo.ServiceBus.Api.DataStores;
using Route66.Demo.ServiceBus.Contracts;

namespace Route66.Demo.ServiceBus.Api.Handlers;

public sealed class NotifyDinnerReadyHandler(IDinnerDataStore dinners, ILogger<NotifyDinnerReadyHandler> logger)
    : IEventHandler<DinnerIsReady>
{
    public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dinners.Notify(context.Message.DinnerId))
            logger.LogInformation("Notifications received {MessageId} for {Dish}.", context.MessageId, context.Message.Dish);
        return Task.CompletedTask;
    }
}
