using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Inbox;

/// <summary>Single-process receipts for tests. This store cannot enlist business writes or survive a restart.</summary>
public sealed class InMemoryInboxStore : IInboxStore, IInboxReceiptLookup, IInboxWorkQuery, IReservationDomain
{
    object IReservationDomain.ReservationDomain => this;

    private readonly TimeProvider _clock;
    private readonly Dictionary<(string Owner, string Id), Reservation> _entries = new();

    public InMemoryInboxStore(TimeProvider? timeProvider = null) => _clock = timeProvider ?? TimeProvider.System;

    public Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_entries)
        {
            return Task.FromResult(_entries.TryGetValue((owner, id), out var entry) && entry.Completed is not null);
        }
    }

    public async Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var key = (owner, id);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task pending;
            lock (_entries)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    var reservation = new Reservation(this, key);
                    _entries.Add(key, reservation);
                    return reservation;
                }

                if (entry.Completed is not null)
                {
                    return null;
                }

                pending = entry.Finished.Task;
            }

            // A reservation is not proof of success. Retry the lookup if the other attempt rolled back.
            await pending.WaitAsync(Timeout.InfiniteTimeSpan, _clock, token);
        }
    }

    public Task<WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_entries)
        {
            var now = _clock.GetUtcNow();
            long count = 0;
            DateTimeOffset? oldest = null;
            foreach (var pair in _entries)
            {
                token.ThrowIfCancellationRequested();
                if (pair.Key.Owner != owner || pair.Value.Completed is not { } completed || now - completed < retention)
                    continue;
                count++;
                if (oldest is null || completed < oldest) oldest = completed;
            }
            return Task.FromResult(new WorkSample { Expired = count, OldestExpired = oldest + retention });
        }
    }

    public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_entries)
        {
            var now = _clock.GetUtcNow();
            var keys = _entries.Where(entry => entry.Key.Owner == owner &&
                    entry.Value.Completed is { } completed && now - completed >= retention)
                .Select(entry => entry.Key).Take(maxCount).ToList();
            foreach (var key in keys)
            {
                _entries.Remove(key);
            }

            return Task.FromResult(keys.Count);
        }
    }

    private sealed class Reservation : IInboxTransaction
    {
        private readonly InMemoryInboxStore _store;
        private readonly (string Owner, string Id) _key;
        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset? Completed { get; private set; }

        public Reservation(InMemoryInboxStore store, (string Owner, string Id) key)
        {
            _store = store;
            _key = key;
        }

        public Task CommitAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_store._entries)
            {
                if (Finished.Task.IsCompleted)
                {
                    throw new InvalidOperationException("This inbox transaction has ended.");
                }

                Completed = _store._clock.GetUtcNow();
                Finished.SetResult(true);
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (_store._entries)
            {
                if (Finished.TrySetResult(false))
                {
                    _store._entries.Remove(_key);
                }
            }

            return default;
        }
    }
}
