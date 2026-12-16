using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Handling;

// A receipt must not prevent delivery to subscribers that own their own outbox.
internal enum ReceiptMode { None, ReserveInbox, CheckInboxHandlers, InboxWithSaga, OutboxWithSaga }

internal delegate ReceiptMode ReceiptSelection(Type contract);

// Probe a previously mixed delivery without opening an ordinary transaction.
internal interface IHandlerReceiptLookup
{
    Task<bool> WasCommittedAsync(MessageMetadata metadata, CancellationToken token);
}

// Registered in saga mapping order. Recovery has no incoming payload, so it
// cannot run the handler or reevaluate a decorator's validation or key mapping.
internal interface ISagaMessageRecovery<TMessage>
{
    Task RetryPendingAsync(MessageMetadata metadata, CancellationToken token);
}
