using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Operations;

/// <summary>Provider-local cache. Only the polling service reads external data.</summary>
internal sealed class OperationsMonitor : IOperationsMonitor
{
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Component> _components;
    private int _polling;
    private volatile bool _stopping;

    internal OperationsMonitor(OperationsOptions settings, TimeProvider clock, IEnumerable<IReceiverProbe> receivers,
        IEnumerable<IWorkerProbe> workers, IEnumerable<IWorkProbe> work)
    {
        _clock = clock;
        var started = clock.GetUtcNow();
        _components = settings.Sources.ToDictionary(s => s.Alias, s =>
            new Component(s, settings, started, receivers, workers, work), StringComparer.Ordinal);
    }

    internal bool Stopping => _stopping;
    internal void Stop() => _stopping = true;
    public Observation? Get(string alias) => _components.GetValueOrDefault(alias)?.View(_clock.GetUtcNow(), _stopping);

    public IReadOnlyList<Observation> Read()
    {
        var now = _clock.GetUtcNow();
        return _components.Values.Select(c => c.View(now, _stopping)).ToArray();
    }

    internal async Task PollAsync(CancellationToken token)
    {
        if (_stopping || Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            await Task.WhenAll(_components.Values.Select(c => c.PollAsync(_clock, token)));
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }
}

internal sealed class Component
{
    private readonly Source _source;
    private readonly OperationsOptions _settings;
    private readonly DateTimeOffset _started;
    private readonly IReceiverProbe? _receiver;
    private readonly IWorkerProbe? _worker;
    private readonly IWorkProbe? _work;
    private readonly object _gate = new();
    private Task? _pending;
    private Sample? _sample;
    private DateTimeOffset? _observed;
    private bool _allowGrace;
    private bool _seenActive;
    private DateTimeOffset? _interruptedAt;
    private DateTimeOffset _changed;
    private string? _failure;

    internal Component(Source source, OperationsOptions settings, DateTimeOffset started, IEnumerable<IReceiverProbe> receivers,
        IEnumerable<IWorkerProbe> workers, IEnumerable<IWorkProbe> work)
    {
        _source = source;
        _settings = settings;
        _changed = _started = started;
        switch (source.Kind)
        {
            case ComponentKind.Receiver:
                _receiver = receivers.SingleOrDefault(r => source.Endpoint is null
                    ? r.EndpointId is null && r.Snapshot.Endpoint == source.Selector
                    : r.EndpointId == source.Endpoint);
                break;
            case ComponentKind.Worker:
                _worker = workers.SingleOrDefault(w => w.Kind == source.Selector);
                break;
            case ComponentKind.Work:
                _work = work.SingleOrDefault(w => w.Kind == source.Selector);
                break;
        }
    }

    private async Task<Sample?> ObserveAsync(DateTimeOffset now, CancellationToken token)
    {
        if (_receiver?.Snapshot is { } receiver)
            return new Sample
            {
                Receiver = receiver,
                ReceivePath = (_receiver as IReceivePathProbe)?.ReceivePath,
                ActiveCallbacks = _receiver.ActiveCallbacks
            };
        if (_worker?.Read() is { } worker) return new Sample { Worker = worker, WorkerInterval = _worker.Interval };
        if (_work is not null && await _work.ReadAsync(now, token) is { } counts)
            return new Sample { Work = counts };
        if (_source.Broker is { } probe && await probe(token) is { } depth &&
            (depth.Backlog.HasValue || depth.DeadLetters.HasValue))
            return new Sample { Broker = depth };
        return null;
    }

    internal async Task PollAsync(TimeProvider clock, CancellationToken token)
    {
        // A timed-out SDK call may ignore cancellation. Never overlap it or let a late result replace the cache.
        if (_pending is { IsCompleted: false }) return;
        token.ThrowIfCancellationRequested();
        // Never run an external probe's cancellation callbacks on the host shutdown thread.
        var cancel = new CancellationTokenSource();
        var probeToken = cancel.Token;
        var now = clock.GetUtcNow();
        var read = Task.Run(() => ObserveAsync(now, probeToken), probeToken);
        _pending = read;
        Sample? result = null;
        var error = "unavailable";
        try
        {
            result = await read.WaitAsync(_settings.ProbeTimeout, clock, token);
            cancel.Dispose();
        }
        catch (Exception exception)
        {
            if (read.IsCompleted)
            {
                // A probe can itself throw TimeoutException. Cancelling an already finished
                // read would run obsolete callbacks and could suppress the next scheduled poll.
                _ = read.Exception;
                cancel.Dispose();
            }
            else _pending = CancelAndDrainAsync(read, cancel);
            token.ThrowIfCancellationRequested();
            error = exception is TimeoutException ? "timeout" : "probe_failed";
        }

        token.ThrowIfCancellationRequested();
        var completed = clock.GetUtcNow();
        // These timestamps describe this process, unlike work ages reported by a storage server.
        if (result?.Receiver?.ChangedAtUtc > completed || result?.ActiveCallbacks < 0 ||
            result?.ReceivePath?.FirstFailureAtUtc > completed || result?.ReceivePath?.LastRecoveryAtUtc > completed ||
            result?.Worker is { } worker && (result.WorkerInterval <= TimeSpan.Zero ||
                worker.LastSuccess > completed || worker.FailedSince > completed))
        {
            result = null;
            error = "invalid_observation";
        }
        lock (_gate)
        {
            if (result is null)
            {
                _failure = error;
                if (_interruptedAt is null || completed < _interruptedAt) _interruptedAt = completed;
                return;
            }
            if (_failure is not null || _observed is null ||
                result.Worker?.LastSuccess.HasValue != _sample?.Worker?.LastSuccess.HasValue ||
                result.Worker?.FailedSince != _sample?.Worker?.FailedSince ||
                WorkReason(result.Work, completed) != WorkReason(_sample?.Work, completed))
                _changed = completed;
            _failure = null;
            _observed = completed;
            TrackInterruption(result, completed);
            _sample = result;
        }
    }

    // A new failure reason is not evidence of recovery. Only a healthy receiver or a
    // successful worker sweep can grant another grace period after an interruption.
    private void TrackInterruption(Sample result, DateTimeOffset completed)
    {
        // Intake can recover and the processor can pause again between two polls.
        // Apply the evidence before deciding which interruption is now in progress.
        var previous = _sample?.ReceivePath;
        if (_interruptedAt is not null && result.ReceivePath?.LastRecoveryAtUtc is { } recovered &&
            recovered != previous?.LastRecoveryAtUtc && recovered >= (previous?.FirstFailureAtUtc ?? _interruptedAt))
        {
            _interruptedAt = null;
            _allowGrace = true;
        }
        if (result.Receiver is { State: not ReceiverState.Active } receiver)
        {
            if (_interruptedAt is null || receiver.ChangedAtUtc < _interruptedAt) _interruptedAt = receiver.ChangedAtUtc;
            if (receiver.State is not (ReceiverState.Paused or ReceiverState.Recovering) ||
                receiver.Cause == ReceiverCause.InvalidHandler)
                _allowGrace = false;
            return;
        }
        if (result.Receiver is not null && !_seenActive)
        {
            // The initial stopped/starting interval belongs to startup. Later restarts
            // cannot erase an existing interruption without positive receive evidence.
            _seenActive = true;
            _interruptedAt = null;
        }
        if (result.ReceivePath is { FirstFailureAtUtc: { } first } path &&
            path.ConsecutiveErrors >= _settings.ReceiveFailureThreshold)
        {
            if (_interruptedAt is null)
            {
                // The counter can remain below threshold through a long idle period.
                // Charge grace only once both the count and duration are established.
                var since = DateTimeOffset.MaxValue - first < _settings.ReceiveFailureDuration
                    ? DateTimeOffset.MaxValue : first + _settings.ReceiveFailureDuration;
                _interruptedAt = since > completed ? since : completed;
                _allowGrace = true;
            }
            return;
        }
        if (result.Worker is { } worker)
        {
            _allowGrace = worker.LastSuccess.HasValue;
            if (worker.FailedSince is { } failed)
            {
                if (_interruptedAt is null || worker.LastSuccess > _interruptedAt || failed < _interruptedAt)
                    _interruptedAt = failed;
                return;
            }
        }
        else _allowGrace = true;
        _interruptedAt = null;
    }

    private static async Task CancelAndDrainAsync(Task read, CancellationTokenSource cancel)
    {
        try
        {
            await Task.WhenAll(read, Task.Run(cancel.Cancel)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Both failures belong to the expired read. Neither may replace the new observation.
        }
        finally
        {
            cancel.Dispose();
        }
    }

    private string? WorkReason(WorkSample? work, DateTimeOffset now)
    {
        if (work is null) return null;
        if (work.Quarantined > 0) return "quarantined";
        return _source.Warning is { } warning && (now - work.OldestDue >= warning || now - work.OldestOverdueSchedule >= warning)
            ? "overdue" : null;
    }

    internal Observation View(DateTimeOffset now, bool stopping)
    {
        lock (_gate)
        {
            var state = _sample?.Receiver;
            var worker = _sample?.Worker;
            var changed = state?.ChangedAtUtc ?? worker?.FailedSince ?? _changed;
            var availability = _observed.HasValue && now - _observed >= _settings.StaleAfter
                ? Availability.Stale : _failure is not null || !_observed.HasValue
                    ? Availability.Unavailable : Availability.Available;

            Observation Result(ComponentStatus status, string reason, DateTimeOffset? since = null) =>
                new(_source, availability, status, reason, _observed, since ?? changed, _sample);

            Observation Down(string reason, DateTimeOffset since, bool immediate = false) =>
                Result(_source.Required && (immediate || now - since >= _settings.RecoveryGrace)
                    ? ComponentStatus.Unhealthy : ComponentStatus.Degraded, reason, since);

            Observation Starting() => now - _started >= _settings.StartupTimeout
                ? Down("startup_timeout", _started, true) : Result(ComponentStatus.Unknown, "starting", _started);

            if (stopping) return Result(ComponentStatus.Unhealthy, "shutdown");
            if (availability == Availability.Stale) return Down("stale", _observed!.Value + _settings.StaleAfter, true);
            if (worker?.LastSuccess is { } success && now - success >= _settings.StaleAfter &&
                (now - success).TotalSeconds >= 3 * _sample!.WorkerInterval.TotalSeconds)
                return Down("sweep_stale", success, true);
            if (_failure is not null) return Down(_failure, _interruptedAt!.Value, !_allowGrace);
            if (_sample is null) return Starting();
            if (state is not null)
            {
                if (state.State == ReceiverState.Active)
                {
                    if (_interruptedAt is { } since && now >= since)
                        return Down("receive_failed", since, !_allowGrace);
                    var recovered = _sample.ReceivePath?.LastRecoveryAtUtc;
                    return Result(ComponentStatus.Healthy, "active", recovered > changed ? recovered : changed);
                }
                if (state.State == ReceiverState.Starting) return Starting();
                if (state.State == ReceiverState.Stopped && state.Cause == ReceiverCause.None && state.ChangedAtUtc <= _started)
                    return Starting();
                var reason = state.Cause == ReceiverCause.None ? state.State.ToString() : state.Cause.ToString();
                return Down(reason, _interruptedAt!.Value, !_allowGrace);
            }
            if (worker is not null)
            {
                if (!worker.LastSuccess.HasValue)
                    return worker.FailedSince is { } failure ? Down("worker_failed", failure, true) : Starting();
                if (worker.FailedSince.HasValue) return Down("worker_failed", _interruptedAt!.Value);
            }
            if (WorkReason(_sample.Work, now) is { } reasonCode)
            {
                if (reasonCode == "overdue")
                {
                    var oldest = _sample.Work!.OldestDue;
                    if (!oldest.HasValue || _sample.Work.OldestOverdueSchedule < oldest)
                        oldest = _sample.Work.OldestOverdueSchedule;
                    var crossed = oldest!.Value + _source.Warning!.Value;
                    if (crossed > changed) changed = crossed;
                }
                return Result(ComponentStatus.Degraded, reasonCode);
            }
            return Result(ComponentStatus.Healthy, "ok");
        }
    }
}
