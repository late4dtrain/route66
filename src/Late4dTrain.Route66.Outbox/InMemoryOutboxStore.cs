using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Outbox;

/// <summary>Process-local test store. Does not enlist database writes or survive a restart.</summary>
public sealed class InMemoryOutboxStore : IOutboxStore, IOutboxReceiptLookup, IReservationDomain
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
                    && item.Value.Payload is not null && item.Value.Available <= now)
                .OrderBy(item => item.Value.Available).FirstOrDefault();
            if (row.Value is null)
            {
                return Task.FromResult<OutboxBatch?>(null);
            }

            var entry = row.Value;
            entry.Lease = Guid.NewGuid().ToString("N");
            entry.Available = AddDelay(now, leaseDuration);
            return Task.FromResult<OutboxBatch?>(new OutboxBatch(owner, row.Key.Id, entry.Lease, entry.Payload!, entry.Index));
        }
    }

    public Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            if (!_rows.TryGetValue((batch.Owner, batch.Id), out var entry) || entry.Lease != batch.LeaseId || entry.Index != nextIndex - 1)
            {
                return Task.FromResult(false);
            }

            entry.Index = nextIndex;
            if (completed)
            {
                entry.Completed = _clock.GetUtcNow();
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
            if (_rows.TryGetValue((batch.Owner, batch.Id), out var entry) && entry.Lease == batch.LeaseId)
            {
                entry.Available = AddDelay(_clock.GetUtcNow(), delay);
                entry.Lease = null;
            }
        }

        return Task.CompletedTask;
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

        public Reservation(InMemoryOutboxStore store, (string Owner, string Id) key, Entry entry)
        {
            _store = store;
            _key = key;
            _entry = entry;
        }

        public Task CommitAsync(string? payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_store._rows)
            {
                if (_entry.Finished.Task.IsCompleted)
                {
                    throw new InvalidOperationException("This outbox transaction has ended.");
                }

                _entry.Available = _store._clock.GetUtcNow();
                _entry.Payload = payload;
                _entry.Completed = payload is null ? _entry.Available : null;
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
                    _store._rows.Remove(_key);
                }
            }

            return default;
        }
    }
}
