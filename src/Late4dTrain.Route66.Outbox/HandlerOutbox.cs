using Late4dTrain.Route66.Execution;
using System.Data.Common;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Outbox;

// Scoped to one attempt. Injected session proxies resolve the active transaction only while the handler runs.
internal sealed class HandlerOutbox : IHandlerOutbox, IOutboxSession, IHandlerReceiptProbe
{
    private readonly OutboxSettings _settings;
    private readonly Func<OutboxDispatcher> _getDispatcher;
    private IOutboxTransaction? _active;

    public HandlerOutbox(OutboxSettings settings, Func<OutboxDispatcher> getDispatcher)
    {
        _settings = settings;
        _getDispatcher = getDispatcher;
    }

    public T Session<T>() where T : class => _active as T ?? throw new InvalidOperationException(
        $"No active {typeof(T).Name}. Select a matching store and use the session inside an enrolled command or event handler.");

    public DbConnection Connection => Session<IOutboxSession>().Connection;
    public DbTransaction Transaction => Session<IOutboxSession>().Transaction;

    public Task<bool> WasCommittedAsync(MessageMetadata metadata, CancellationToken token) =>
        CheckReceiptAsync(metadata, ordinary: false, token);

    public Task<bool> IsDuplicateAsync(Type contract, MessageMetadata metadata, CancellationToken token) =>
        CheckReceiptAsync(metadata, ordinary: true, token);

    private async Task<bool> CheckReceiptAsync(MessageMetadata metadata, bool ordinary, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dispatcher = _getDispatcher();
        DeliveryReservation.CheckAvailable(dispatcher.Store, dispatcher.Owner, metadata.Identity.StorageKey);
        if (dispatcher.Store is ICommittedReceiptLookup lookup)
        {
            await dispatcher.EnsureReadyAsync(token);
            if (!await lookup.IsCommittedAsync(dispatcher.Owner, metadata.Identity.StorageKey, token))
            {
                return false;
            }
        }
        else if (ordinary)
        {
            // A custom store may only support the atomic reservation. Roll it
            // back before reading the body, and never reserve for saga-only groups.
            await dispatcher.EnsureReadyAsync(token);
            await using var reservation = await dispatcher.Store.BeginAsync(dispatcher.Owner, metadata.Identity.StorageKey, token);
            if (reservation is not null)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (ordinary)
        {
            OutboxLog.Duplicate(dispatcher.Logger, metadata.MessageId);
        }

        await dispatcher.TryDispatchAsync(metadata.Identity.StorageKey, token);
        return true;
    }

    public async Task ExecuteAsync(Type contract, MessageMetadata metadata, Func<Task> handle, CancellationToken token)
    {
        // Resolving the dispatcher constructs the store, even when no transaction is opened.
        if (!_settings.AppliesTo(contract))
        {
            await handle();
            return;
        }

        token.ThrowIfCancellationRequested();
        var dispatcher = _getDispatcher();
        DeliveryReservation.CheckAvailable(dispatcher.Store, dispatcher.Owner, metadata.Identity.StorageKey);
        await dispatcher.EnsureReadyAsync(token);
        var id = metadata.Identity.StorageKey;
        var transaction = await dispatcher.Store.BeginAsync(dispatcher.Owner, id, token);
        if (transaction is null)
        {
            OutboxLog.Duplicate(dispatcher.Logger, metadata.MessageId);
            await dispatcher.TryDispatchAsync(id, token);
            return;
        }

        string? payload;
        try
        {
            token.ThrowIfCancellationRequested();
            using var reservation = new DeliveryReservation(dispatcher.Store, dispatcher.Owner, id);
            var batch = new OutgoingBatch(dispatcher.TypeNames, _settings.Json);
            try
            {
                _active = transaction;
                using var capture = OutgoingCaptureScope.Enter(dispatcher.Router, batch);
                await handle();
            }
            finally
            {
                _active = null;
                batch.Close();
            }

            token.ThrowIfCancellationRequested();
            payload = batch.Serialize();
            token.ThrowIfCancellationRequested();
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
                OutboxLog.CleanupFailed(dispatcher.Logger, exception, id);
            }
        }

        // Release the connection before a Direct child dispatch starts another transaction.
        if (payload is not null)
        {
            await dispatcher.TryDispatchAsync(id, token);
        }
    }
}
