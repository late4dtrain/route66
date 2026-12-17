using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Outbox;

internal sealed class OutboxWorker : BackgroundService
{
    private readonly OutboxDispatcher _dispatcher;
    private readonly TimeProvider _clock;
    private readonly CleanupSweep? _cleanup;
    private Task _purge = Task.CompletedTask;
    private readonly object _health = new();
    private long _dispatchFailures;

    public OutboxWorker(OutboxDispatcher dispatcher, TimeProvider clock, CleanupOptions? cleanup)
    {
        _dispatcher = dispatcher;
        _clock = clock;
        _cleanup = cleanup is null ? null : new CleanupSweep(cleanup, clock);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Do not block host startup on the first sweep, even with a synchronous store.
        await Task.Yield();
        try
        {
            await PollAsync(stoppingToken);
        }
        finally
        {
            await _purge;
        }
    }

    private async Task PollAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_cleanup is null)
                {
                    await _dispatcher.DrainAsync(stoppingToken);
                    _dispatcher.Worker.Succeeded(_clock.GetUtcNow());
                }
                else
                {
                    var count = await _dispatcher.DispatchDueAsync(stoppingToken);
                    // A slow store cannot delay the next due sweep or start overlapping purges.
                    if (_purge.IsCompleted && !_cleanup.BackingOff)
                        _purge = CleanupAsync(_cleanup, count == _dispatcher.Settings.BatchSize, _dispatchFailures, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                lock (_health)
                {
                    _dispatchFailures++;
                    _dispatcher.Worker.Failed(_clock.GetUtcNow());
                }
                OutboxLog.SweepFailed(_dispatcher.Logger, exception);
            }

            await _clock.Delay(_dispatcher.Settings.PollInterval, stoppingToken);
        }
    }

    private async Task CleanupAsync(CleanupSweep cleanup, bool busy, long dispatchFailures, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            await cleanup.RunAsync(_dispatcher.PurgePageAsync, _dispatcher.Settings.PollInterval, token, busy);
            lock (_health)
            {
                // An earlier pass must not clear a more recent delivery failure.
                if (_dispatchFailures == dispatchFailures) _dispatcher.Worker.Succeeded(_clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _dispatcher.Worker.Failed(_clock.GetUtcNow());
            OutboxLog.SweepFailed(_dispatcher.Logger, exception);
        }
    }
}
