using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Inbox;

internal sealed class InboxCleanupService : BackgroundService
{
    private readonly InboxMaintenance _inbox;
    private readonly TimeProvider _clock;

    public InboxCleanupService(InboxMaintenance inbox, TimeProvider clock)
    {
        _inbox = inbox;
        _clock = clock;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _inbox.PurgeAsync(stoppingToken);
                _inbox.Worker.Succeeded(_clock.GetUtcNow());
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
