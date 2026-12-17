using System.Data.Common;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Inbox;

// One scoped session per attempt. An exception returns to recoverability only after rollback.
internal sealed class HandlerInbox : IHandlerExecutionPolicy, IInboxSession, IInboxSessionAccessor
{
    private readonly InboxMaintenance _inbox;
    private readonly Route66Metrics _metrics;
    private IInboxTransaction? _active;

    public HandlerInbox(InboxMaintenance inbox, Route66Metrics metrics)
    {
        _inbox = inbox;
        _metrics = metrics;
    }

    public T GetRequired<T>() where T : class => _active as T ?? throw new InvalidOperationException(
        $"No active {typeof(T).Name}. Use a matching inbox store and access the session inside an enrolled handler.");

    public DbConnection Connection => GetRequired<IInboxSession>().Connection;
    public DbTransaction Transaction => GetRequired<IInboxSession>().Transaction;

    public async ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token)
    {
        var metadata = delivery.Metadata;
        var ordinary = purpose == ProbePurpose.BeforeMaterialization;
        token.ThrowIfCancellationRequested();
        DeliveryReservation.CheckAvailable(DeliveryReservation.DomainFor(_inbox.Store), _inbox.Owner, metadata.Identity.StorageKey);
        if (_inbox.Store is IInboxReceiptLookup lookup)
        {
            await _inbox.EnsureReadyAsync(token);
            if (!await lookup.IsCommittedAsync(_inbox.Owner, metadata.Identity.StorageKey, token))
            {
                return ProbeResult.Unknown;
            }
        }
        else if (ordinary)
        {
            // Reservation-only stores signal duplicates only through BeginAsync. Release a
            // fresh reservation before the serializer can request a connection.
            await _inbox.EnsureReadyAsync(token);
            await using var reservation = await _inbox.Store.BeginAsync(_inbox.Owner, metadata.Identity.StorageKey, token);
            if (reservation is not null)
            {
                return ProbeResult.Unknown;
            }
        }
        else
        {
            return ProbeResult.Unsupported;
        }

        // Either kind of positive probe skips this delivery before ExecuteAsync.
        RecordDuplicate(delivery.Contract, metadata);
        return ProbeResult.Committed;
    }

    private void RecordDuplicate(Type contract, MessageMetadata metadata)
    {
        InboxLog.Duplicate(_inbox.Logger, contract.FullName, metadata.MessageId);
        _metrics.RecordSkipped(contract, "inbox_duplicate");
    }

    public async Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage
    {
        var metadata = attempt.Delivery.Metadata;
        var contract = attempt.Delivery.Contract;
        token.ThrowIfCancellationRequested();
        var id = metadata.Identity.StorageKey;
        DeliveryReservation.CheckAvailable(DeliveryReservation.DomainFor(_inbox.Store), _inbox.Owner, id);
        await _inbox.EnsureReadyAsync(token);
        var transaction = await _inbox.Store.BeginAsync(_inbox.Owner, id, token);
        if (transaction is null)
        {
            RecordDuplicate(contract, metadata);
            return ExecutionOutcome.Duplicate;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            using var reservation = new DeliveryReservation(DeliveryReservation.DomainFor(_inbox.Store), _inbox.Owner, id);
            _active = transaction;
            await attempt.InvokeAsync(token);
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

        return ExecutionOutcome.Handled;
    }
}
