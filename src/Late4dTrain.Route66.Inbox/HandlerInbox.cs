using System.Data.Common;
using System.Diagnostics;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Inbox;

// One scoped session per attempt. An exception returns to recoverability only after rollback.
internal sealed class HandlerInbox : IHandlerInbox, IInboxSession, IHandlerReceiptProbe
{
    private readonly InboxMaintenance _inbox;
    private readonly Route66Metrics _metrics;
    private IInboxTransaction? _active;

    public HandlerInbox(InboxMaintenance inbox, Route66Metrics metrics)
    {
        _inbox = inbox;
        _metrics = metrics;
    }

    public T Session<T>() where T : class => _active as T ?? throw new InvalidOperationException(
        $"No active {typeof(T).Name}. Use a matching inbox store and access the session inside an enrolled handler.");

    public DbConnection Connection => Session<IInboxSession>().Connection;
    public DbTransaction Transaction => Session<IInboxSession>().Transaction;

    public async Task<bool> WasCommittedAsync(MessageMetadata metadata, CancellationToken token)
    {
        DeliveryReservation.CheckAvailable(_inbox.Store, _inbox.Owner, metadata.Identity.StorageKey);
        if (_inbox.Store is not ICommittedReceiptLookup lookup)
        {
            return false;
        }

        await _inbox.EnsureReadyAsync(token);
        return await lookup.IsCommittedAsync(_inbox.Owner, metadata.Identity.StorageKey, token);
    }

    public async Task<bool> IsDuplicateAsync(Type contract, MessageMetadata metadata, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DeliveryReservation.CheckAvailable(_inbox.Store, _inbox.Owner, metadata.Identity.StorageKey);
        if (_inbox.Store is ICommittedReceiptLookup)
        {
            if (!await WasCommittedAsync(metadata, token))
            {
                return false;
            }
        }
        else
        {
            // Older stores signal duplicates only through BeginAsync. Release a
            // fresh reservation before the serializer can request a connection.
            await _inbox.EnsureReadyAsync(token);
            await using var reservation = await _inbox.Store.BeginAsync(_inbox.Owner, metadata.Identity.StorageKey, token);
            if (reservation is not null)
            {
                return false;
            }
        }

        RecordDuplicate(contract, metadata);
        return true;
    }

    private void RecordDuplicate(Type contract, MessageMetadata metadata)
    {
        InboxLog.Duplicate(_inbox.Logger, contract.FullName, metadata.MessageId);
        _metrics.SkippedMessages.Add(1, new TagList
        {
            { "route66.message.type", contract.FullName },
            { "route66.skip_reason", "inbox_duplicate" }
        });
        Activity.Current?.SetTag("route66.skip_reason", "inbox_duplicate");
    }

    public async Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var id = metadata.Identity.StorageKey;
        DeliveryReservation.CheckAvailable(_inbox.Store, _inbox.Owner, id);
        await _inbox.EnsureReadyAsync(token);
        var transaction = await _inbox.Store.BeginAsync(_inbox.Owner, id, token);
        if (transaction is null)
        {
            RecordDuplicate(contract, metadata);
            return;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            using var reservation = new DeliveryReservation(_inbox.Store, _inbox.Owner, id);
            _active = transaction;
            await handle();
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(token);
            InboxLog.Committed(_inbox.Logger, contract.FullName, metadata.MessageId);
        }
        finally
        {
            _active = null;
            try
            {
                await transaction.DisposeAsync();
            }
            catch (Exception exception)
            {
                // Preserve an original rejection or cancellation. A committed delivery must not be retried for cleanup.
                InboxLog.CleanupFailed(_inbox.Logger, exception, metadata.MessageId);
            }
        }
    }
}
