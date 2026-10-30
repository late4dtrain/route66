using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Abstractions.Handlers;

public interface IEventHandler<in TEvent>
    where TEvent : IEvent
{
    Task HandleAsync(IMessageContext<TEvent> context, CancellationToken cancellationToken = default);
}
