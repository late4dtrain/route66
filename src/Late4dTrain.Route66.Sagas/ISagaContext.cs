using Late4dTrain.Route66.Abstractions.Handlers;

namespace Late4dTrain.Route66.Sagas;

// What a saga step receives: the message context, plus the saga's state. Commands and events the step sends or
// publishes are stored with the state in one write and sent once it is saved; they are dropped if saving loses a race
// with another message for the same saga, because the step then runs again on the newer state. Scheduling, cancelling
// and queries happen at once.
public interface ISagaContext<TState, out TMessage> : IMessageContext<TMessage>
    where TState : class
{
    // The key this saga instance is found by, taken from the message by its StartsWith or ContinuesWith mapping.
    string SagaKey { get; }

    // Loaded before the step and saved after it. Change it in place.
    TState State { get; }

    // True when this message started the saga.
    bool IsNew { get; }

    bool IsFinished { get; }

    // The saga is done: its state is deleted once this step has finished. Later messages for it are ignored, unless one
    // of its starting messages begins it again.
    void Finish();
}
