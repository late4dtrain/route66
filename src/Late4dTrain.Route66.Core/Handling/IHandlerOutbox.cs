using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Handling;

// Implemented by the optional outbox package. One invocation covers all ordinary subscribers
// to a delivery. The saga adapters own a different atomic write and their own outbox.
// Only a committed duplicate can return successfully without calling handle.
internal interface IHandlerOutbox
{
    Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token);
}

internal interface IManagesOwnOutbox { }
