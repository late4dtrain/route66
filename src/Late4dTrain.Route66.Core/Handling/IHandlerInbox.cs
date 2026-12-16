using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Handling;

// The optional inbox wraps one ordinary handler attempt. Only a committed
// duplicate can return successfully without calling handle.
internal interface IHandlerInbox
{
    Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token);
}
