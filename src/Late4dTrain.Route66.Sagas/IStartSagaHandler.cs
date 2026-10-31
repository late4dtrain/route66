using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// Handles a message that can create the saga when no state exists for its key.
public interface IStartSagaHandler<TState, in TMessage> : ISagaHandler<TState, TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
}
