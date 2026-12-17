using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Inbox;

internal sealed class InboxCleanupService : BackgroundService
{
    private readonly InboxMaintenance _inbox;
    private readonly TimeProvider _clock;
    private readonly CleanupSweep? _cleanup;

    public InboxCleanupService(InboxMaintenance inbox, TimeProvider clock, CleanupOptions? cleanup)
    {
        _inbox = inbox;
        _clock = clock;
        _cleanup = cleanup is null ? null : new CleanupSweep(cleanup, clock);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_cleanup is null) await _inbox.PurgeAsync(stoppingToken);
                else await _cleanup.RunAsync(_inbox.PurgePageAsync, _inbox.Settings.CleanupInterval, stoppingToken);
                if (_cleanup?.BackingOff != true) _inbox.Worker.Succeeded(_clock.GetUtcNow());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _inbox.Worker.Failed(_clock.GetUtcNow());
                InboxLog.PurgeFailed(_inbox.Logger, exception);
            }

            await _clock.Delay(_inbox.Settings.CleanupInterval, stoppingToken);
        }
    }
}
