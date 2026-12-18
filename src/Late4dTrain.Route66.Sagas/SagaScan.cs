using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// A position advances on physical work, including records a caller may never see.
internal sealed class SagaPosition
{
    public string? AfterKey;
    public string? Continuation;
    public string? AfterTimer;

    public SagaPosition Copy() => (SagaPosition)MemberwiseClone();

    public void Advance(string key)
    {
        AfterKey = key;
        Continuation = null;
        AfterTimer = null;
    }
}

// One independent budget per scan. Only store reads use its timeout. After admission,
// publication, version checks and timer execution retain their own cancellation contracts.
internal sealed class SagaReader
{
    private readonly ISagaStateStore _store;
    private readonly SagaReadLimits _limits;
    private readonly TimeProvider _clock;
    private readonly long _start;
    private int _pages;
    private int _records;

    public SagaReader(ISagaStateStore store, SagaSettings settings)
    {
        _store = store;
        _limits = settings.ReadLimits;
        _clock = settings.Clock;
        _start = _clock.GetTimestamp();
    }

    private TimeSpan Remaining => _limits.Timeout - _clock.GetElapsedTime(_start);
    public bool HasTime => Remaining > TimeSpan.Zero;
    public bool CanScan => _pages < _limits.MaxPages && _records < _limits.MaxRecords && HasTime;

    public async Task<SagaKeyPage> PageAsync(string name, SagaPageKind kind, DateTimeOffset cutoff,
        SagaPosition position, int requested, CancellationToken token)
    {
        var limit = Math.Min(Math.Min(requested, _limits.PageSize), _limits.MaxRecords - _records);
        _pages++;
        SagaKeyPage page;
        if (_store is ISagaPageQuery query)
        {
            page = await ReadAsync(ct => query.ReadPageAsync(name, kind, cutoff, position.AfterKey,
                position.Continuation, limit, ct), token);
        }
        else if (_store is ISagaMaintenanceQuery maintenance && kind != SagaPageKind.Timers)
        {
            var keys = await ReadAsync(ct => maintenance.FindMaintenanceKeysAsync(name,
                kind == SagaPageKind.Pending ? null : cutoff, position.AfterKey, limit, ct), token);
            page = new SagaKeyPage(keys.Select(key => new SagaCandidate(key, string.Empty)).ToList(), keys.Count == limit);
        }
        else throw new NotSupportedException("This operation requires ISagaPageQuery.");

        if (page.Items.Count > limit || page.Items.Any(item => item.Key == position.AfterKey) ||
            page.Items.Count != page.Items.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() ||
            page.Continuation is not null && page.Continuation == position.Continuation)
            throw new InvalidOperationException("The saga store exceeded its page limit or failed to advance.");
        _records += page.Items.Count;
        if (page.Items.Count == 0) position.Continuation = page.Continuation;
        return page;
    }

    public Task<StoredSagaState?> ContinueTimersAsync(string name, string key, CancellationToken token)
    {
        _records++;
        return ReadAsync(ct => _store.FindAsync(name, key, ct), token);
    }

    public async Task<StoredSagaState?> FindAsync(string name, SagaCandidate candidate, CancellationToken token)
    {
        var row = await ReadAsync(ct => _store.FindAsync(name, candidate.Key, ct), token);
        // Older custom maintenance queries project keys only. With versioned pages never
        // dispatch a replacement that may no longer match the age or maintenance cutoff.
        return _store is ISagaPageQuery && candidate.Version != row?.Version ? null : row;
    }

    internal async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasTime) throw new TimeoutException("Saga read budget exhausted.");
        // A custom store may block before it returns a task or in a cancellation callback.
        // Isolate only the read. A late result can never resume the worker's processing loop.
        var request = new CancellationTokenSource();
        var task = Task.Run(() =>
        {
            request.Token.ThrowIfCancellationRequested();
            if (!HasTime) throw new TimeoutException("Saga read budget exhausted.");
            return read(request.Token);
        }, request.Token);
        try
        {
            var remaining = Remaining;
            var result = await task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _clock, token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!HasTime) throw new TimeoutException("Saga read budget exhausted.");
            return result;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            if (task.IsCompleted)
            {
                _ = task.Exception;
                request.Dispose();
            }
            else _ = CancelAndObserveAsync(request, task);
        }
    }

    private static async Task CancelAndObserveAsync(CancellationTokenSource request, Task read)
    {
        try { await Task.WhenAll(read, Task.Run(request.Cancel)).ConfigureAwait(false); }
        catch (Exception) { /* The caller has already cancelled or timed out. */ }
        finally { request.Dispose(); }
    }
}

// One cursor per registered name. Rotate after each page even if it was empty,
// entirely foreign or blocked. A pass keeps its original age cutoff until exhaustion.
internal sealed class SagaSweep
{
    private readonly string[] _names;
    private readonly Dictionary<string, (SagaPosition Position, DateTimeOffset Cutoff)> _positions = new(StringComparer.Ordinal);
    private int _next;
    private int _running;

    public SagaSweep(SagaSettings settings) => _names = settings.SagaNames.ToArray();

    public async Task<int> RunAsync(SagaReader reader, SagaPageKind kind, DateTimeOffset cutoff,
        Func<string, SagaCandidate, Task<bool>> visit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0) return 0;
        try
        {
            var count = 0;
            var finished = new HashSet<string>(StringComparer.Ordinal);
            while (finished.Count < _names.Length && reader.CanScan && count < 100)
            {
                var name = _names[_next];
                _next = (_next + 1) % _names.Length;
                if (finished.Contains(name)) continue;
                if (!_positions.TryGetValue(name, out var scan))
                    _positions.Add(name, scan = (new SagaPosition(), cutoff));

                var page = await reader.PageAsync(name, kind, scan.Cutoff, scan.Position, 100 - count, token);
                foreach (var item in page.Items)
                {
                    token.ThrowIfCancellationRequested();
                    if (!reader.HasTime) return count;
                    try
                    {
                        if (await visit(name, item)) count++;
                    }
                    catch (TimeoutException) when (!reader.HasTime && !token.IsCancellationRequested)
                    {
                        // A single unresponsive row must not pin this pass. Retry it after wrapping.
                        scan.Position.Advance(item.Key);
                        throw;
                    }
                    scan.Position.Advance(item.Key);
                }
                if (page.HasMore) continue;
                _positions.Remove(name);
                // A full last page can leave an empty trailing seek. Retry with today's
                // cutoff only if we have not handled any current-pass work.
                if (page.Items.Count != 0 || count != 0 || scan.Cutoff >= cutoff)
                    finished.Add(name);
            }
            token.ThrowIfCancellationRequested();
            return count;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }
}
