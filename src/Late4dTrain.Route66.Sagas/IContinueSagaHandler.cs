using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// Handles a message only while the saga has state for its key.
public interface IContinueSagaHandler<TState, in TMessage> : ISagaHandler<TState, TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
}
