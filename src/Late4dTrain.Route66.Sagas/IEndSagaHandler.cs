using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// Handles a message that completes the saga after the handler returns successfully.
public interface IEndSagaHandler<TState, in TMessage> : ISagaHandler<TState, TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
}
