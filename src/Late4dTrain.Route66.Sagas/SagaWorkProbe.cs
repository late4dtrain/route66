using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Optional bounded read of rows with pending sends or maintenance. Exclude business state and outgoing batches.</summary>
public interface ISagaWorkQuery
{
    Task<IReadOnlyList<SagaWorkRow>> ReadWorkAsync(string sagaName, int limit, CancellationToken token);
}

/// <summary>Opaque history for ownership checks. Supply the last modification time only for pending sends.</summary>
public sealed class SagaWorkRow
{
    public SagaWorkRow(string? handledMessageIds, DateTimeOffset? pendingUpdatedAt)
    {
        History = handledMessageIds;
        PendingUpdatedAt = pendingUpdatedAt;
    }

    internal string? History { get; }
    internal DateTimeOffset? PendingUpdatedAt { get; }
}

public sealed partial class SagaRecoveryOperations : IWorkProbe
{
    internal WorkerProbe Worker => _settings.Worker;
    string IWorkProbe.Kind => Worker.Kind;

    async Task<WorkSample?> IWorkProbe.ReadAsync(DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_store is not ISagaWorkQuery query) return null;

        // A name may be shared by multiple owners. Cap projected rows, including foreign rows,
        // before interpreting their engine metadata. Never advance the maintenance cursor.
        const int limit = 256;
        var remaining = limit;
        bool estimated = false;
        long due = 0, retries = 0, quarantined = 0, leased = 0, expired = 0;
        DateTimeOffset? oldest = null, oldestRetry = null, overdue = null, oldestExpired = null;
        foreach (var name in _settings.SagaNames)
        {
            var rows = await query.ReadWorkAsync(name, remaining + 1, token);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (remaining-- == 0)
                {
                    estimated = true;
                    break;
                }
                var pending = row.PendingUpdatedAt.HasValue;
                // State is deliberately absent from this projection. The runner verifies it before executing a timer.
                SagaHistory history;
                try
                {
                    history = SagaHistory.Read(row.History, pending, hasState: true);
                }
                catch (Exception error) when (SagaHistory.IsUnreadable(error))
                {
                    // Unknown ownership must not hide the other readable rows or count as our work.
                    estimated = true;
                    continue;
                }
                if (!history.BelongsTo(_settings, name)) continue;
                if (row.PendingUpdatedAt is { } updated)
                {
                    if (history.Failure?.Quarantined == true) quarantined++;
                    else if (now - updated > _resender.ResendAfter && history.Failure?.IsBlocked(now) != true)
                    {
                        var available = updated + _resender.ResendAfter;
                        if (history.Failure?.RetryAt is { } retry)
                        {
                            if (retry > available) available = retry;
                            retries++;
                            Earliest(ref oldestRetry, available);
                        }
                        due++;
                        Earliest(ref oldest, available);
                    }
                }
                if (history.Deadlines is { } deadlines)
                {
                    var busy = history.MaintenanceLeaseUntil > now;
                    foreach (var deadline in deadlines)
                    {
                        if (deadline.QuarantineRevision is not null)
                        {
                            quarantined++;
                            continue;
                        }
                        if (deadline.DueAt <= now) Earliest(ref overdue, deadline.DueAt);
                        if (deadline.LeaseUntil > now) leased++;
                        var available = deadline.EligibleAt;
                        if (pending || busy || available > now) continue;
                        if (deadline.FirstFailure.HasValue)
                        {
                            retries++;
                            Earliest(ref oldestRetry, available);
                        }
                        due++;
                        Earliest(ref oldest, available);
                    }
                }
                if (!pending && history.Markers is { } markers)
                {
                    foreach (var marker in markers)
                    {
                        if (marker.ExpiresAt > now) continue;
                        expired++;
                        Earliest(ref oldestExpired, marker.ExpiresAt);
                    }
                }
            }
            if (remaining < 0) break;
        }
        return new WorkSample
        {
            Due = due,
            OldestDue = oldest,
            EligibleRetries = retries,
            OldestEligibleRetry = oldestRetry,
            OldestOverdueSchedule = overdue,
            Quarantined = quarantined,
            Leased = leased,
            Expired = expired,
            OldestExpired = oldestExpired,
            Estimated = estimated
        };
    }

    private static void Earliest(ref DateTimeOffset? current, DateTimeOffset candidate)
    {
        if (current is null || candidate < current) current = candidate;
    }
}
