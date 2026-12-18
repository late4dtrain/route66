using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Own the original state and history separately from the handler's mutable snapshot.
// Only this heartbeat advances Version until the runner joins it for the final save.
internal sealed class SagaDeadlineLease : IDisposable
{
    private readonly string _name;
    private readonly string _key;
    private readonly SagaSettings _settings;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _heartbeat;
    private int _stopped;
    private long _expiryTicks;

    internal SagaDeadlineLease(ISagaStateStore store, SagaSettings settings, string name, string key, SagaDeadline timer,
        SagaHistory history, StoredSagaState snapshot, CancellationTokenSource execution)
    {
        _settings = settings;
        _name = name;
        _key = key;
        Deadline = timer;
        Snapshot = snapshot;
        Version = snapshot.Version;
        _expiryTicks = timer.LeaseUntil!.Value.UtcDateTime.Ticks;
        _heartbeat = RenewAsync(store, history, execution);
    }

    public SagaDeadline Deadline { get; }
    public StoredSagaState Snapshot { get; }
    public string Version { get; private set; }
    private bool Lost { get; set; }
    public bool Expired => _settings.Clock.GetUtcNow().UtcDateTime.Ticks >= Volatile.Read(ref _expiryTicks);
    public bool Committed { get; set; }

    private async Task RenewAsync(ISagaStateStore store, SagaHistory history, CancellationTokenSource execution)
    {
        var duration = _settings.DeadlinePolicy.LeaseDuration;
        var interval = TimeSpan.FromTicks(duration.Ticks / 3);
        try
        {
            while (true)
            {
                try
                {
                    await _settings.Clock.Delay(interval, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                if (_stop.IsCancellationRequested) return;
                var now = _settings.Clock.GetUtcNow();
                var previous = Deadline.LeaseUntil!.Value;
                if (now >= previous) break;
                Deadline.LeaseUntil = now + duration;
                // Do not abort an active conditional renewal when the handler returns.
                // The save must use its new version, or discard the handler's result.
                using var expiry = _settings.Clock.CreateCancellationTokenSource(previous - now);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(execution.Token, expiry.Token);
                var renewal = store.UpdateAsync(_name, _key, history.Record(Snapshot.State, null), Version, request.Token);
                try
                {
                    Version = await renewal.WaitAsync(Timeout.InfiniteTimeSpan, _settings.Clock, request.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The store may ignore cancellation. Observe a late fault without ever saving this result.
                    _ = renewal.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    break;
                }
                if (request.IsCancellationRequested || _settings.Clock.GetUtcNow() >= previous) break;
                Volatile.Write(ref _expiryTicks, Deadline.LeaseUntil.Value.UtcDateTime.Ticks);
            }
        }
        catch (Exception)
        {
            // A failed or ambiguous write cannot authorise a save.
        }

        Lost = true;
        execution.Cancel();
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0) _stop.Cancel();
        await _heartbeat.ConfigureAwait(false);
        if (!Committed && (Lost || Expired))
            throw new SagaConflictException(_name, _key);
    }

    public void Dispose() => _stop.Dispose();
}

public sealed partial class SagaRecoveryOperations
{
    private async Task ExecuteDeadlineAsync(string name, string key, StoredSagaState stored, SagaHistory history,
        SagaDeadline timer, CancellationToken token)
    {
        var now = _settings.Clock.GetUtcNow();
        var policy = _settings.DeadlinePolicy;
        if (timer.LeaseUntil is { } abandoned)
        {
            // The previous claim counted this attempt before invoking user code.
            timer.FirstFailure ??= abandoned;
            timer.ReasonCode = "lease_expired";
        }

        if (timer.Attempts >= policy.MaxAttempts ||
            timer.FirstFailure is { } first && now - first >= policy.MaxAge)
        {
            await FailAsync(stored.Version, timer.Attempts >= policy.MaxAttempts ? "lease_expired" : "age_limit", true);
            return;
        }

        timer.Attempts++;
        SagaDeadlineHandler handler;
        Func<JsonElement, object?>? convert;
        try
        {
            (handler, convert) = _settings.Contracts.Resolve(name, timer, _handlers);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // An unresolved timer must not block other due timers on the same key.
            await FailAsync(stored.Version, "mapping", true);
            return;
        }

        timer.LeaseId = Guid.NewGuid().ToString("N");
        timer.LeaseUntil = now + policy.LeaseDuration;
        timer.RetryAt = null;
        var record = history.Record(stored.State, null);
        var version = await _store.UpdateAsync(name, key, record, stored.Version, token);
        var snapshot = new StoredSagaState(record.State, null, record.HandledMessageIds, version, record.MaintenanceAt);
        if (timer.LeaseUntil <= _settings.Clock.GetUtcNow()) throw new SagaConflictException(name, key);

        using var timeout = _settings.Clock.CreateCancellationTokenSource(policy.ExecutionTimeout);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var claim = new SagaDeadlineLease(_store, _settings, name, key, timer, history, snapshot, execution);
        var ct = execution.Token;
        var call = Task.Run(() => handler.Invoke(claim, key, convert, ct), ct);
        string? reason = null;
        try
        {
            await call.WaitAsync(Timeout.InfiniteTimeSpan, _settings.Clock, ct);
        }
        catch (SagaConflictException)
        {
            // A competing revision owns the state. Never write a retry over it.
            throw;
        }
        catch (Exception error)
        {
            if (!call.IsCompletedSuccessfully)
                _ = call.ContinueWith(failed => { _ = failed.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            reason = timeout.IsCancellationRequested ? "timeout" :
                error is SagaDeadlineConversionException ? "conversion" : "handler";
        }
        finally
        {
            await claim.StopAsync();
        }

        token.ThrowIfCancellationRequested();
        if (!claim.Committed && reason is not null)
            await FailAsync(claim.Version, reason, reason == "conversion");

        async Task FailAsync(string revision, string code, bool permanent)
        {
            var failed = _settings.Clock.GetUtcNow();
            timer.FirstFailure ??= failed;
            timer.ReasonCode = code;
            timer.LeaseId = null;
            timer.LeaseUntil = null;
            var quarantine = permanent || timer.Attempts >= policy.MaxAttempts ||
                failed + policy.RetryDelay - timer.FirstFailure.Value >= policy.MaxAge;
            timer.QuarantineRevision = quarantine ? Guid.NewGuid().ToString("N") : null;
            timer.RetryAt = quarantine ? null : failed + policy.RetryDelay;
            await _store.UpdateAsync(name, key, history.Record(stored.State, null), revision, token);
            Worker.Progress(_settings.Clock.GetUtcNow());
            _settings.Metrics.Recovery(quarantine ? "deadline_quarantined" : "deadline_deferred");
            if (quarantine) SagaLog.DeadlineQuarantined(_logger, name, key, timer.Name, timer.Attempts, code);
        }
    }
}
