using System.Data.Common;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Outbox;

// Scoped to one attempt. Injected session proxies resolve the active transaction only while the handler runs.
internal sealed class HandlerOutbox : IHandlerOutbox, IOutboxSession, IHandlerReceiptLookup
{
    private readonly OutboxDispatcher _dispatcher;
    private IOutboxTransaction? _active;

    public HandlerOutbox(OutboxDispatcher dispatcher) => _dispatcher = dispatcher;

    public T Session<T>() where T : class => _active as T ?? throw new InvalidOperationException(
        $"No active {typeof(T).Name}. Select a matching store and use the session inside an enrolled command or event handler.");

    public DbConnection Connection => Session<IOutboxSession>().Connection;
    public DbTransaction Transaction => Session<IOutboxSession>().Transaction;

    public async Task<bool> WasCommittedAsync(MessageMetadata metadata, CancellationToken token)
    {
        if (_dispatcher.Store is not ICommittedReceiptLookup lookup)
        {
            return false;
        }

        await _dispatcher.EnsureReadyAsync(token);
        if (!await lookup.IsCommittedAsync(_dispatcher.Owner, metadata.ReceiptId, token))
        {
            return false;
        }

        await _dispatcher.TryDispatchAsync(metadata.ReceiptId, token);
        return true;
    }

    public async Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token)
    {
        if (!_dispatcher.Settings.AppliesTo(contract))
        {
            await handle();
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dispatcher.EnsureReadyAsync(token);
        var id = metadata.ReceiptId;
        var transaction = await _dispatcher.Store.BeginAsync(_dispatcher.Owner, id, token);
        if (transaction is null)
        {
            OutboxLog.Duplicate(_dispatcher.Logger, metadata.MessageId);
            await _dispatcher.TryDispatchAsync(id, token);
            return;
        }

        var batch = new OutgoingBatch(_dispatcher.Router, _dispatcher.TypeNames, _dispatcher.Settings.Json);
        string? payload;
        try
        {
            try
            {
                _active = transaction;
                using var capture = OutboxScope.Enter(batch);
                await handle();
            }
            finally
            {
                _active = null;
                batch.Close();
            }

            token.ThrowIfCancellationRequested();
            payload = batch.Serialize();
            await transaction.CommitAsync(payload, token);
        }
        finally
        {
            try
            {
                await transaction.DisposeAsync();
            }
            catch (Exception exception)
            {
                // Never retry committed work because cleanup failed, or replace an earlier handler failure.
                OutboxLog.CleanupFailed(_dispatcher.Logger, exception, id);
            }
        }

        // Release the connection before a Direct child dispatch starts another transaction.
        if (payload is not null)
        {
            await _dispatcher.TryDispatchAsync(id, token);
        }
    }
}
