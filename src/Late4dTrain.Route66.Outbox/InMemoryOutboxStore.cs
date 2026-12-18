using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Outbox;

/// <summary>Process-local test store. Does not enlist database writes or survive a restart.</summary>
public sealed class InMemoryOutboxStore : IProducerOutboxStore, IOutboxRecoveryStore, IOutboxLeaseStore, IOutboxReceiptLookup, IOutboxWorkQuery, IReservationDomain
{
    object IReservationDomain.ReservationDomain => this;

    private readonly TimeProvider _clock;
    private readonly Dictionary<(string Owner, string Id), Entry> _rows = new();

    public InMemoryOutboxStore(TimeProvider? timeProvider = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
    }

    public Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult(_rows.TryGetValue((owner, id), out var entry) && entry.Committed);
        }
    }

    public Task<string?> FindOperationAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult(_rows.TryGetValue((owner, id), out var entry) && entry.Committed ? entry.Operation : null);
        }
    }

    public Task<bool> CancelAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            if (!CanCancel(owner, id, now))
            {
                return Task.FromResult(false);
            }
            FinishSchedule(owner, id, now);
            return Task.FromResult(true);
        }
    }

    private bool CanCancel(string owner, string id, DateTimeOffset now) =>
        _rows.TryGetValue((owner, id), out var entry) && entry.DueAt > now &&
        entry.Lease is null && !entry.Cancelling && entry.Payload is not null && entry.RecoveryData is null;

    // The last child starts retention only after the parent also finished its immediate batch.
    private void FinishSchedule(string owner, string id, DateTimeOffset now)
    {
        var entry = _rows[(owner, id)];
        var parent = entry.Parent!;
        if (entry.RecoveryData is null)
        {
            _rows.Remove((owner, id));
        }
        else
        {
            // Keep the resume audit until retention, without the application payload.
            entry.Parent = null;
            entry.Lease = null;
            entry.Payload = null;
            entry.Completed = now;
        }
        if (--parent.Pending == 0 && parent.Payload is null)
        {
            parent.Completed = now;
        }
    }

    public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var key = (owner, id);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task pending;
            lock (_rows)
            {
                if (!_rows.TryGetValue(key, out var entry))
                {
                    entry = new Entry();
                    _rows.Add(key, entry);
                    return new Reservation(this, key, entry);
                }

                if (entry.Committed)
                {
                    return null;
                }

                pending = entry.Finished.Task;
            }

            // A concurrent attempt can still roll back, so absence of a committed row is not a duplicate.
            await pending.WaitAsync(Timeout.InfiniteTimeSpan, _clock, token);
        }
    }

    public Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            var row = _rows.Where(item => item.Key.Owner == owner && (id is null || item.Key.Id == id)
                    && item.Value.Payload is not null && item.Value.Available <= now && !item.Value.Cancelling
                    && item.Value.QuarantineRevision is null)
                .OrderBy(item => item.Value.Available).ThenBy(item => item.Key.Id, StringComparer.Ordinal).FirstOrDefault();
            if (row.Value is null)
            {
                return Task.FromResult<OutboxBatch?>(null);
            }

            var entry = row.Value;
            entry.Lease = Guid.NewGuid().ToString("N");
            entry.Available = AddDelay(now, leaseDuration);
            return Task.FromResult<OutboxBatch?>(new OutboxBatch(owner, row.Key.Id, entry.Lease, entry.Payload!, entry.Index,
                entry.DueAt, entry.RecoveryData, entry.AttemptData));
        }
    }

    public Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan leaseDuration, string? attemptData, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            if (!_rows.TryGetValue((batch.Owner, batch.Id), out var row) || row.Lease is null ||
                row.Lease != batch.LeaseId || row.Available <= now || row.Index != cursor || row.Payload is null ||
                row.QuarantineRevision is not null || row.Cancelling || row.Completed is not null ||
                attemptData is not null && row.AttemptData is not null)
                return Task.FromResult(false);

            row.Available = AddDelay(now, leaseDuration);
            row.AttemptData ??= attemptData;
            return Task.FromResult(true);
        }
    }

    public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            if (!_rows.TryGetValue((batch.Owner, batch.Id), out var entry) || entry.Lease is null ||
                entry.Lease != batch.LeaseId || entry.Available <= now || entry.Index != nextIndex - 1 ||
                entry.Parent is not null && (!completed || nextIndex != 1))
            {
                return Task.FromResult(false);
            }

            entry.Index = nextIndex;
            entry.AttemptData = null;
            if (completed && entry.Parent is not null)
            {
                FinishSchedule(batch.Owner, batch.Id, now);
            }
            else if (completed)
            {
                entry.Completed = entry.Pending == 0 ? now : null;
                entry.Payload = null;
                entry.Lease = null;
            }

            return Task.FromResult(true);
        }
    }

    public Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            if (_rows.TryGetValue((batch.Owner, batch.Id), out var entry) && entry.Lease is not null &&
                entry.Lease == batch.LeaseId && entry.Available > now)
            {
                entry.Available = AddDelay(now, delay);
                entry.Lease = null;
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string recoveryData, Guid? quarantineRevision,
        TimeSpan retryDelay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            if (!_rows.TryGetValue((batch.Owner, batch.Id), out var row) || row.Lease is null ||
                row.Lease != batch.LeaseId || row.Available <= now || row.Index != cursor)
            {
                return Task.FromResult(false);
            }
            row.RecoveryData = recoveryData;
            row.AttemptData = null;
            row.QuarantineRevision = quarantineRevision;
            row.Available = AddDelay(now, retryDelay);
            row.Lease = null;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? afterId, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult<IReadOnlyList<OutboxRecoveryRow>>(_rows
                .Where(row => row.Key.Owner == owner && row.Value.QuarantineRevision.HasValue &&
                    string.CompareOrdinal(row.Key.Id, afterId) > 0)
                .OrderBy(row => row.Key.Id, StringComparer.Ordinal).Take(count)
                .Select(row => new OutboxRecoveryRow(row.Key.Id, row.Value.QuarantineRevision, row.Value.RecoveryData)).ToArray());
        }
    }

    public Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult(_rows.TryGetValue((owner, id), out var row) &&
                (row.QuarantineRevision.HasValue || row.RecoveryData is not null)
                ? new OutboxRecoveryRow(id, row.QuarantineRevision, row.RecoveryData) : null);
        }
    }

    public Task<bool> TryResumeAsync(string owner, string id, Guid revision, string recoveryData, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            if (!_rows.TryGetValue((owner, id), out var row) || row.QuarantineRevision != revision)
            {
                return Task.FromResult(false);
            }
            row.RecoveryData = recoveryData;
            row.QuarantineRevision = null;
            row.Available = _clock.GetUtcNow();
            return Task.FromResult(true);
        }
    }

    public Task<WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            long due = 0, retry = 0, leased = 0, expired = 0, quarantined = 0;
            DateTimeOffset? oldest = null, oldestRetry = null, overdue = null, completed = null;
            foreach (var pair in _rows)
            {
                token.ThrowIfCancellationRequested();
                var row = pair.Value;
                if (pair.Key.Owner != owner || !row.Committed) continue;
                if (row.Completed is { } time && now - time >= retention)
                {
                    expired++;
                    if (completed is null || time < completed) completed = time;
                }
                if (row.Payload is null) continue;
                if (row.DueAt <= now && (overdue is null || row.DueAt < overdue)) overdue = row.DueAt;
                if (row.QuarantineRevision.HasValue) quarantined++;
                else if (row.Lease is not null && row.Available > now) leased++;
                else if (!row.Cancelling && row.Available <= now)
                {
                    due++;
                    if (oldest is null || row.Available < oldest) oldest = row.Available;
                    if (row.RecoveryData is null) continue;
                    retry++;
                    if (oldestRetry is null || row.Available < oldestRetry) oldestRetry = row.Available;
                }
            }
            return Task.FromResult(new WorkSample
            {
                Due = due,
                OldestDue = oldest,
                EligibleRetries = retry,
                OldestEligibleRetry = oldestRetry,
                OldestOverdueSchedule = overdue,
                Leased = leased,
                Quarantined = quarantined,
                Expired = expired,
                OldestExpired = completed + retention
            });
        }
    }

    public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var now = _clock.GetUtcNow();
            var expired = _rows.Where(item => item.Key.Owner == owner && item.Value.Completed is { } date && now - date >= retention)
                .Select(item => item.Key).Take(maxCount).ToList();
            foreach (var key in expired)
            {
                _rows.Remove(key);
            }

            return Task.FromResult(expired.Count);
        }
    }

    private static DateTimeOffset AddDelay(DateTimeOffset now, TimeSpan delay)
        => delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;

    private sealed class Entry
    {
        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Committed { get; set; }
        public string? Operation { get; set; }
        public string? RecoveryData { get; set; }
        public string? AttemptData { get; set; }
        public Guid? QuarantineRevision { get; set; }
        public Entry? Parent { get; set; }
        public DateTimeOffset? DueAt { get; set; }
        public int Pending { get; set; }
        public bool Cancelling { get; set; }
        public string? Payload { get; set; }
        public string? Lease { get; set; }
        public int Index { get; set; }
        public DateTimeOffset Available { get; set; }
        public DateTimeOffset? Completed { get; set; }
    }

    private sealed class Reservation : IOutboxTransaction
    {
        private readonly InMemoryOutboxStore _store;
        private readonly (string Owner, string Id) _key;
        private readonly Entry _entry;
        private readonly List<string> _cancellations = new();

        public Reservation(InMemoryOutboxStore store, (string Owner, string Id) key, Entry entry)
        {
            _store = store;
            _key = key;
            _entry = entry;
        }

        public Task<bool> CancelAsync(string id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_store._rows)
            {
                if (_entry.Finished.Task.IsCompleted)
                {
                    throw new InvalidOperationException("This outbox transaction has ended.");
                }
                if (!_store.CanCancel(_key.Owner, id, _store._clock.GetUtcNow()))
                {
                    return Task.FromResult(false);
                }
                _cancellations.Add(id);
                _store._rows[(_key.Owner, id)].Cancelling = true;
                return Task.FromResult(true);
            }
        }

        public Task CommitAsync(string? payload, string? operation, IReadOnlyList<OutboxSchedule> schedules, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_store._rows)
            {
                if (_entry.Finished.Task.IsCompleted)
                {
                    throw new InvalidOperationException("This outbox transaction has ended.");
                }

                var children = schedules.ToDictionary(s => (_key.Owner, s.Id), s => new Entry
                {
                    Committed = true,
                    Payload = s.Payload,
                    Parent = _entry,
                    DueAt = s.DueAt,
                    Available = s.DueAt
                });
                if (children.Keys.Any(_store._rows.ContainsKey))
                {
                    throw new InvalidOperationException("An outbox schedule ID is already reserved.");
                }
                token.ThrowIfCancellationRequested();
                var now = _store._clock.GetUtcNow();
                foreach (var child in children)
                {
                    _store._rows.Add(child.Key, child.Value);
                }
                foreach (var id in _cancellations)
                {
                    _store.FinishSchedule(_key.Owner, id, now);
                }
                _entry.Available = now;
                _entry.Payload = payload;
                _entry.Operation = operation;
                _entry.Pending = children.Count;
                _entry.Completed = payload is null && children.Count == 0 ? now : null;
                _entry.Committed = true;
                _entry.Finished.SetResult(true);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_store._rows)
            {
                if (_entry.Finished.TrySetResult(false))
                {
                    foreach (var id in _cancellations)
                    {
                        _store._rows[(_key.Owner, id)].Cancelling = false;
                    }
                    _store._rows.Remove(_key);
                }
            }

            return default;
        }
    }
}
