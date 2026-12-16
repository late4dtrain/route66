using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Handling;

internal enum InboxMode { None, Reserve, CheckSubscribers }

internal delegate InboxMode InboxSelection(Type contract);

// The optional inbox wraps exactly one handler attempt, before resolving scoped handlers.
internal interface IHandlerInbox
{
    Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token);
}
