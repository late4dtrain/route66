using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Handling;

// A receipt must not prevent delivery to subscribers that own their own outbox.
internal enum ReceiptMode { None, ReserveInbox, CheckInboxHandlers, OutboxWithSaga }

internal delegate ReceiptMode ReceiptSelection(Type contract);

// Registered separately from the handler so an ordinary decorator cannot
// hide the saga's saved sends. Recovery never calls the decorated business handler.
internal interface ISagaMessageRecovery<TMessage>
{
    Type AdapterType { get; }
    Task RetryPendingAsync(MessageContext<TMessage> context, CancellationToken token);
}
