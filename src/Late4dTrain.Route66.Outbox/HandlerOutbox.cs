using Late4dTrain.Route66.Execution;
using System.Data.Common;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

// Scoped to one attempt. Injected session proxies resolve the active transaction only while the handler runs.
internal sealed class HandlerOutbox : IHandlerExecutionPolicy, IOutboxSession, IOutboxSessionAccessor
{
    private readonly OutboxSettings _settings;
    private readonly Func<OutboxDispatcher> _getDispatcher;
    private IOutboxTransaction? _active;

    public HandlerOutbox(OutboxSettings settings, Func<OutboxDispatcher> getDispatcher)
    {
        _settings = settings;
        _getDispatcher = getDispatcher;
    }

    public T GetRequired<T>() where T : class => _active as T ?? throw new InvalidOperationException(
        $"No active {typeof(T).Name}. Select a matching store and use the session inside an enrolled command or event handler.");

    public DbConnection Connection => GetRequired<IOutboxSession>().Connection;
    public DbTransaction Transaction => GetRequired<IOutboxSession>().Transaction;

    public async ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token)
    {
        var metadata = delivery.Metadata;
        var ordinary = purpose == ProbePurpose.BeforeMaterialization;
        token.ThrowIfCancellationRequested();
        var dispatcher = _getDispatcher();
        DeliveryReservation.CheckAvailable(DeliveryReservation.DomainFor(dispatcher.Store), dispatcher.Owner, metadata.Identity.StorageKey);
        if (dispatcher.Store is IOutboxReceiptLookup lookup)
        {
            await dispatcher.EnsureReadyAsync(token);
            if (!await lookup.IsCommittedAsync(dispatcher.Owner, metadata.Identity.StorageKey, token))
            {
                return ProbeResult.Unknown;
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
                return ProbeResult.Unknown;
            }
        }
        else
        {
            return ProbeResult.Unsupported;
        }

        if (ordinary)
        {
            OutboxLog.Duplicate(dispatcher.Logger, metadata.MessageId);
        }

        await dispatcher.TryDispatchAsync(metadata.Identity.StorageKey, token);
        return ProbeResult.Committed;
    }

    public async Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage
    {
        var metadata = attempt.Delivery.Metadata;
        token.ThrowIfCancellationRequested();
        var dispatcher = _getDispatcher();
        DeliveryReservation.CheckAvailable(DeliveryReservation.DomainFor(dispatcher.Store), dispatcher.Owner, metadata.Identity.StorageKey);
        await dispatcher.EnsureReadyAsync(token);
        var id = metadata.Identity.StorageKey;
        var transaction = await dispatcher.Store.BeginAsync(dispatcher.Owner, id, token);
        if (transaction is null)
        {
            OutboxLog.Duplicate(dispatcher.Logger, metadata.MessageId);
            await dispatcher.TryDispatchAsync(id, token);
            return ExecutionOutcome.Duplicate;
        }

        string? payload;
        try
        {
            token.ThrowIfCancellationRequested();
            using var reservation = new DeliveryReservation(DeliveryReservation.DomainFor(dispatcher.Store), dispatcher.Owner, id);
            var batch = new OutgoingBatch(dispatcher.TypeNames, _settings.Json);
            try
            {
                _active = transaction;
                using var capture = OutgoingCaptureScope.Enter(dispatcher.Router, batch);
                await attempt.InvokeAsync(token);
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

        return ExecutionOutcome.Handled;
    }
}
