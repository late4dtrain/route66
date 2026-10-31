using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.Sagas;

// Handles a message that cancels the saga after the handler returns successfully.
public interface ICancelSagaHandler<TState, in TMessage> : ISagaHandler<TState, TMessage>
    where TState : class, new()
    where TMessage : IMessage
{
}
