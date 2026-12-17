using System.Diagnostics;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Capacity;

/// <summary>FIFO admission, token bucket and failure window owned by one cached broker destination.</summary>
public sealed class DestinationGate : IDisposable
{
    private enum Circuit { Closed, Open, Probing }

    private readonly BrokerCapacityOptions _options;
    private readonly TimeProvider _clock;
    private readonly Route66Metrics _metrics;
    private readonly TagList _tags;
    private readonly LinkedList<TaskCompletionSource<bool>> _waiting = new();
    private readonly Queue<long> _failures = new();
    private readonly Random _random = new();
    private long _generation;
    private long _opened;
    private TimeSpan _cooldown;
    private Circuit _state;
    private long _refilled;
    private double _tokens;
    private int _limit;
    private int _active;
    private bool _disposed;

    public DestinationGate(string system, string destination, BrokerCapacityOptions options, Route66Metrics metrics, TimeProvider clock)
    {
        _options = options?.Snapshot() ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _tags = new TagList { { MessagingTags.System, system }, { MessagingTags.DestinationName, destination } };
        _refilled = clock.GetTimestamp();
        _tokens = _options.Burst;
        _limit = _options.MaxInFlight;
        _metrics.AdmissionAvailable.TryAdd(_limit, _tags);
    }

    public async Task<AdmissionLease> EnterAsync(CancellationToken token, int count = 1)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        var start = _clock.GetTimestamp();
        LinkedListNode<TaskCompletionSource<bool>>? waiter = null;
        long generation = 0;
        try
        {
            while (true)
            {
                TimeSpan delay;
                Task wake;
                lock (_waiting)
                {
                    token.ThrowIfCancellationRequested();
                    if (_disposed) throw new ObjectDisposedException(nameof(DestinationGate));
                    if (_options.Burst != 0 && count > _options.Burst) throw new BrokerOverloadedException("batch_too_large");
                    var now = _clock.GetTimestamp();
                    if (_state == Circuit.Open)
                    {
                        var remaining = _cooldown - _clock.GetElapsedTime(_opened, now);
                        // Delay timers use whole milliseconds. Do not resume just before the circuit can probe.
                        if (remaining > TimeSpan.Zero)
                            throw new BrokerOverloadedException("circuit_open", TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
                    }
                    if ((waiter != null && generation != _generation) || _state == Circuit.Probing)
                        throw new BrokerOverloadedException("circuit_open");

                    delay = _options.AdmissionTimeout - _clock.GetElapsedTime(start, now);
                    if (delay <= TimeSpan.Zero) throw new BrokerOverloadedException("timeout");
                    if (_waiting.First == waiter && _active < _limit)
                    {
                        var refill = Refill(count, now);
                        if (refill == TimeSpan.Zero)
                        {
                            var available = Available;
                            if (_state == Circuit.Open) Transition(Circuit.Probing, "probing");
                            if (_options.Burst > 0) _tokens -= count;
                            _active++;
                            _metrics.AdmissionAvailable.TryAdd(Available - available, _tags);
                            _metrics.AdmissionInFlight.TryAdd(1, _tags);
                            return new AdmissionLease(this, _generation);
                        }
                        if (refill < delay) delay = refill;
                    }

                    if (waiter is null)
                    {
                        if (_waiting.Count >= _options.QueueLimit) throw new BrokerOverloadedException("queue_full");
                        generation = _generation;
                        waiter = _waiting.AddLast(Signal());
                        _metrics.AdmissionQueued.TryAdd(1, _tags);
                    }
                    else if (waiter.Value.Task.IsCompleted)
                    {
                        waiter.Value = Signal();
                    }
                    wake = waiter.Value.Task;
                }
                try
                {
                    // WaitAsync truncates fractional milliseconds. Rounding down to zero would spin
                    // synchronously and keep the caller from releasing an already held lease.
                    var timeout = TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));
                    await wake.WaitAsync(timeout, _clock, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Both a token refill and the absolute admission deadline wake the head.
                }
            }
        }
        catch (BrokerOverloadedException error)
        {
            var tags = _tags;
            tags.Add("route66.reason", error.Reason);
            _metrics.AdmissionRejected.TryAdd(1, tags);
            throw;
        }
        finally
        {
            if (waiter is not null)
            {
                lock (_waiting)
                {
                    _waiting.Remove(waiter);
                    // Publish the decrement before another caller can take this queue slot.
                    _metrics.AdmissionQueued.TryAdd(-1, _tags);
                    _waiting.First?.Value.TrySetResult(true);
                }
            }
            _metrics.AdmissionDuration.TryRecord(_clock.GetElapsedTime(start).TotalSeconds, _tags);
        }
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TimeSpan Refill(int count, long now)
    {
        if (_options.Burst == 0) return TimeSpan.Zero;
        _tokens = Math.Min(_options.Burst, _tokens + _clock.GetElapsedTime(_refilled, now).TotalSeconds * _options.RatePerSecond);
        _refilled = now;
        return _tokens >= count ? TimeSpan.Zero :
            TimeSpan.FromMilliseconds(Math.Ceiling((count - _tokens) * 1000 / _options.RatePerSecond));
    }

    private int Available => _disposed || _state != Circuit.Closed ? 0 : Math.Max(0, _limit - _active);

    internal void Release(long generation, bool success, bool failure, bool throttled)
    {
        lock (_waiting)
        {
            var available = Available;
            _active--;
            _metrics.AdmissionInFlight.TryAdd(-1, _tags);
            if (!_disposed && generation == _generation)
            {
                if (_state == Circuit.Probing)
                {
                    if (success)
                    {
                        _limit = 1;
                        Transition(Circuit.Closed, "closed");
                    }
                    else if (failure) Open();
                    else
                    {
                        // A caller cancellation or a local validation error says nothing about recovery.
                        // The previous cooldown has elapsed, so the next caller may probe immediately.
                        Transition(Circuit.Open, "open");
                    }
                }
                else if (failure)
                {
                    var now = _clock.GetTimestamp();
                    while (_failures.Count > 0 && _clock.GetElapsedTime(_failures.Peek(), now) >= _options.FailureWindow)
                        _failures.Dequeue();
                    _failures.Enqueue(now);
                    if (_failures.Count >= _options.FailureThreshold) Open();
                }
                else if (success && _limit < _options.MaxInFlight) _limit++;
            }
            _waiting.First?.Value.TrySetResult(true);
            _metrics.AdmissionAvailable.TryAdd(Available - available, _tags);
        }
        if (throttled) _metrics.BrokerThrottled.TryAdd(1, _tags);
    }

    private void Open()
    {
        _generation++;
        _failures.Clear();
        _opened = _clock.GetTimestamp();
        _cooldown = TimeSpan.FromTicks((long)(_options.BreakDuration.Ticks * (1 + _options.JitterFraction * _random.NextDouble())));
        Transition(Circuit.Open, "open");
        foreach (var waiter in _waiting) waiter.TrySetResult(true);
    }

    private void Transition(Circuit state, string name)
    {
        _state = state;
        var tags = _tags;
        tags.Add("route66.state", name);
        _metrics.CircuitTransitions.TryAdd(1, tags);
    }

    public void Dispose()
    {
        lock (_waiting)
        {
            if (_disposed) return;
            var available = Available;
            _disposed = true;
            foreach (var waiter in _waiting) waiter.TrySetResult(true);
            _metrics.AdmissionAvailable.TryAdd(-available, _tags);
        }
    }
}
