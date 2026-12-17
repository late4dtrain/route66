namespace Late4dTrain.Route66.Diagnostics;

/// <summary>A local background worker. Reading a sample performs no I/O and never starts work.</summary>
public interface IWorkerProbe
{
    string Kind { get; }
    TimeSpan Interval { get; }
    WorkerSample Read();
}

/// <summary>Replica-local sweep times and cumulative counts for the life of a single service provider.</summary>
public sealed class WorkerSample
{
    public DateTimeOffset? LastSuccess { get; init; }
    public DateTimeOffset? LastFailure { get; init; }
    public DateTimeOffset? FailedSince { get; init; }
    public DateTimeOffset? LastProgress { get; init; }
    public long Attempts { get; init; }
    public long LeaseLosses { get; init; }
    public long Purged { get; init; }
}

/// <summary>Thread-safe recorder for an individual worker, including concurrent immediate dispatches.</summary>
public sealed class WorkerProbe : IWorkerProbe
{
    private readonly object _gate = new();
    private DateTimeOffset? _lastSuccess;
    private DateTimeOffset? _lastFailure;
    private DateTimeOffset? _failedSince;
    private DateTimeOffset? _lastProgress;
    private long _attempts;
    private long _leaseLosses;
    private long _purged;

    public WorkerProbe(string kind, TimeSpan interval)
    {
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("Supply a worker role.", nameof(kind));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        Kind = kind;
        Interval = interval;
    }

    public string Kind { get; }
    public TimeSpan Interval { get; }

    public WorkerSample Read()
    {
        lock (_gate)
        {
            return new WorkerSample
            {
                LastSuccess = _lastSuccess,
                LastFailure = _lastFailure,
                FailedSince = _failedSince,
                LastProgress = _lastProgress,
                Attempts = _attempts,
                LeaseLosses = _leaseLosses,
                Purged = _purged
            };
        }
    }

    /// <summary>A complete sweep, even when there was nothing to do.</summary>
    public void Succeeded(DateTimeOffset now)
    {
        lock (_gate)
        {
            _lastSuccess = now;
            _failedSince = null;
        }
    }

    public void Failed(DateTimeOffset now)
    {
        lock (_gate)
        {
            _lastFailure = now;
            _failedSince ??= now;
        }
    }

    public void Attempt()
    {
        lock (_gate) _attempts++;
    }

    public void LeaseLost()
    {
        lock (_gate) _leaseLosses++;
    }

    /// <summary>A confirmed checkpoint or purge. Lease acquisition alone is not progress.</summary>
    public void Progress(DateTimeOffset now, int purged = 0)
    {
        if (purged < 0) throw new ArgumentOutOfRangeException(nameof(purged));
        lock (_gate)
        {
            if (_lastProgress is null || now > _lastProgress) _lastProgress = now;
            _purged += purged;
        }
    }
}
