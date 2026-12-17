using System.Data.Common;
using System.Diagnostics;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Inbox;

// One scoped session per attempt. An exception returns to recoverability only after rollback.
internal sealed class HandlerInbox : IHandlerInbox, IInboxSession, IHandlerReceiptProbe
{
    private static readonly AsyncLocal<HandlerInbox?> Current = new();
    private readonly InboxMaintenance _inbox;
    private readonly Route66Metrics _metrics;
    private IInboxTransaction? _active;
    private HandlerInbox? _parent;
    private string? _receipt;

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
        if (_inbox.Store is not ICommittedReceiptLookup lookup)
        {
            return false;
        }

        await _inbox.EnsureReadyAsync(token);
        return await lookup.IsCommittedAsync(_inbox.Owner, metadata.ReceiptId, token);
    }

    public async Task<bool> IsDuplicateAsync(Type contract, MessageMetadata metadata, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureNotReservedByCaller(metadata.ReceiptId);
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
            await using var reservation = await _inbox.Store.BeginAsync(_inbox.Owner, metadata.ReceiptId, token);
            if (reservation is not null)
            {
                return false;
            }
        }

        RecordDuplicate(contract, metadata);
        return true;
    }

    private void EnsureNotReservedByCaller(string id)
    {
        // A nested Direct send that explicitly reuses its caller's identity would
        // otherwise wait for the very transaction that is awaiting this send.
        for (var parent = Current.Value; parent is not null; parent = parent._parent)
        {
            if (parent._receipt == id && parent._inbox.Owner == _inbox.Owner)
            {
                throw new InvalidOperationException("A nested delivery cannot reuse a message ID reserved by its caller.");
            }
        }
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
        var id = metadata.ReceiptId;
        EnsureNotReservedByCaller(id);
        await _inbox.EnsureReadyAsync(token);
        var transaction = await _inbox.Store.BeginAsync(_inbox.Owner, id, token);
        if (transaction is null)
        {
            RecordDuplicate(contract, metadata);
            return;
        }

        _parent = Current.Value;
        _receipt = id;
        Current.Value = this;
        try
        {
            token.ThrowIfCancellationRequested();
            _active = transaction;
            await handle();
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(token);
            InboxLog.Committed(_inbox.Logger, contract.FullName, metadata.MessageId);
        }
        finally
        {
            Current.Value = _parent;
            _parent = null;
            _receipt = null;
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
