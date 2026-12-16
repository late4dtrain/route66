using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;

namespace Late4dTrain.Route66.Handling;

// Implemented by the optional outbox package. One invocation covers all ordinary subscribers
// to a delivery. The saga adapters own a different atomic write and their own outbox.
// Only a committed duplicate can return successfully without calling handle.
internal interface IHandlerOutbox
{
    Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token);
}

internal interface IManagesOwnOutbox { }

internal interface IOutgoingBatch
{
    Route66Router Router { get; }
    void Enqueue<TMessage>(TMessage message, bool command, CancellationToken token) where TMessage : IMessage;
}

// Flows across awaits and through injected routers as well as message contexts. A nested
// dispatch (for example a Direct query) has its own boundary and never inherits the batch.
internal static class OutboxScope
{
    private static readonly AsyncLocal<IOutgoingBatch?> Current = new();

    public static IOutgoingBatch? For(Route66Router router)
    {
        var batch = Current.Value;
        return ReferenceEquals(batch?.Router, router) ? batch : null;
    }

    public static IDisposable? Enter(IOutgoingBatch? batch)
    {
        var previous = Current.Value;
        if (previous == batch)
        {
            return null;
        }

        Current.Value = batch;
        return new Restore(previous);
    }

    private sealed class Restore : IDisposable
    {
        private readonly IOutgoingBatch? _previous;

        public Restore(IOutgoingBatch? previous) => _previous = previous;
        public void Dispose() => Current.Value = _previous;
    }
}
