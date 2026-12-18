using System.Text.Json;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Recovery;

public sealed partial class RecoveryDispatcher
{
    /// <summary>Claim and process at most one configured page and purge expired completion markers.</summary>
    public async Task<int> DrainAsync(CancellationToken token = default)
    {
        await InitializeAsync(token);
        var now = Now.UtcDateTime.Ticks;
        var page = await _store.ScanAsync(_owner, RecoveryScan.Due, now, null, _policy.BatchSize, token);
        if (page.Count != 0)
        {
            var age = Math.Max(0, (now - page[0].AvailableAt) / (double)TimeSpan.TicksPerSecond);
            try { _age.Record(age); }
            catch (Exception) { /* A broken listener must not stall this page. */ }
        }
        var claimed = 0;
        foreach (var entry in page)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Owner != _owner) continue;
            var row = await FindAsync(entry.Key, token);
            if (row is null || row.Revision != entry.Revision ||
                row.Status is not (RecoveryStatus.Pending or RecoveryStatus.Leased) ||
                row.AvailableAt > Now.UtcDateTime.Ticks) continue;
            SavedDelivery item;
            try
            {
                item = SavedDelivery.Read(row);
            }
            catch (JsonException)
            {
                // Preserve evidence and allow later rows to advance. Never execute an invalid document.
                var parked = new RecoveryRow(_owner, row.Key, Guid.NewGuid().ToString("N"),
                    RecoveryStatus.Quarantined, 0, row.Document, row.EndpointId);
                if (await _store.TryWriteAsync(parked, row.Revision, null, token)) Count("invalid_record");
                continue;
            }

            if (row.Status == RecoveryStatus.Leased) item.Interruptions++;
            item.Fence = checked(item.Fence + 1);
            var lease = new Claim(item.Row(RecoveryStatus.Leased, (Now + _policy.LeaseDuration).UtcDateTime.Ticks));
            if (!await _store.TryWriteAsync(lease.Row, row.Revision, null, token)) continue;
            claimed++;
            Count("claimed");
            token.ThrowIfCancellationRequested();
            if (Now.UtcDateTime.Ticks >= lease.Row.AvailableAt)
            {
                Worker.LeaseLost();
                Count("lease_lost");
                continue;
            }
            await ReplayAsync(lease, item, token);
        }

        now = Now.UtcDateTime.Ticks;
        var expired = await _store.ScanAsync(_owner, RecoveryScan.Expired, now, null, _policy.BatchSize, token);
        foreach (var row in expired)
        {
            if (row.Owner == _owner && row.Status == RecoveryStatus.Completed && row.AvailableAt <= now &&
                await _store.TryPurgeAsync(_owner, row.Key, row.Revision, now, token))
                Worker.Progress(Now, 1);
        }
        return claimed;
    }

    private sealed class Claim
    {
        public Claim(RecoveryRow row) => Row = row;
        public RecoveryRow Row { get; set; }
        public bool Lost { get; set; }
    }

    private async Task RenewAsync(Claim claim, CancellationTokenSource execution, CancellationToken stop)
    {
        var interval = TimeSpan.FromTicks(_policy.LeaseDuration.Ticks / 3);
        try
        {
            while (true)
            {
                await _clock.Delay(interval, stop);
                var current = claim.Row;
                var now = Now;
                var renewal = new RecoveryRow(_owner, current.Key, Guid.NewGuid().ToString("N"), current.Status,
                    (now + _policy.LeaseDuration).UtcDateTime.Ticks, current.Document, current.EndpointId);
                // Do not cancel an in-flight renewal when the callback finishes. Its revision
                // must be known before the final conditional transition.
                if (now.UtcDateTime.Ticks >= current.AvailableAt ||
                    !await _store.TryWriteAsync(renewal, current.Revision, now.UtcDateTime.Ticks, execution.Token))
                {
                    break;
                }
                claim.Row = renewal;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            _logger.LogWarning("Recovery lease renewal failed. Leaving the record for a later claim.");
        }
        claim.Lost = true;
        execution.Cancel();
    }

    private async Task ReplayAsync(Claim claim, SavedDelivery item, CancellationToken token)
    {
        var reason = Blocked(item);
        var status = RecoveryStatus.Quarantined;
        if (reason is null && Now - item.BudgetStart >= _policy.MaxAge)
        {
            reason = "age_limit";
        }
        // A replacement worker can have a lower limit than the one that scheduled this attempt.
        if (reason is null && item.Attempts >= _policy.MaxAttempts)
        {
            reason = "attempt_limit";
        }

        if (reason is null)
        {
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
            var renew = RenewAsync(claim, execution, heartbeat.Token);
            item.Attempts++;
            item.TotalAttempts++;
            Worker.Attempt();
            Count("attempt");
            try
            {
                // Invoke the processor directly, never its handoff adapter or an outgoing router.
                var result = await _endpoints[item.EndpointId].Processor.ReplayAsync(item.Envelope!, execution.Token);
                if (result.IsFiltered)
                    reason = "filter_changed";
                else if (result.IsHandled)
                    status = RecoveryStatus.Completed;
                else
                    reason = "permanent";
            }
            catch (OperationCanceledException) when (claim.Lost && !token.IsCancellationRequested)
            {
                // The handler observed cancellation after losing the lease.
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (RequiredHandlerUnavailableException)
            {
                reason = "handler_missing";
            }
            catch (Exception error)
            {
                reason = (error as RetryableDeliveryException)?.ReasonCode ?? "processing_error";
                if (item.Attempts < _policy.MaxAttempts && Now - item.BudgetStart < _policy.MaxAge)
                    status = RecoveryStatus.Pending;
            }
            finally
            {
                heartbeat.Cancel();
                await renew;
            }
        }

        token.ThrowIfCancellationRequested();
        var now = Now;
        if (status == RecoveryStatus.Completed && item.Envelope is { } message)
        {
            // Retain identity and digest for duplicate detection without retaining the business payload.
            item.Envelope = new(message.Id, message.Source, message.Type, message.Time, message.DataContentType,
                message.CorrelationId, message.CausationId, ReadOnlyMemory<byte>.Empty);
        }
        if (reason is not null) item.ErrorCode = reason;
        var available = status switch
        {
            RecoveryStatus.Completed => (now + _policy.Retention).UtcDateTime.Ticks,
            RecoveryStatus.Pending => Due(item, now),
            _ => 0
        };
        if (claim.Lost || now.UtcDateTime.Ticks >= claim.Row.AvailableAt ||
            !await _store.TryWriteAsync(item.Row(status, available), claim.Row.Revision, now.UtcDateTime.Ticks, token))
        {
            Worker.LeaseLost();
            Count("lease_lost");
            return;
        }
        if (status == RecoveryStatus.Completed) Worker.Progress(Now);
        Count(status switch
        {
            RecoveryStatus.Completed => "completed",
            RecoveryStatus.Pending => "deferred",
            _ => "quarantined"
        });
    }
}
