using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Outbox;

internal sealed class OutboxWorker : BackgroundService
{
    private readonly OutboxDispatcher _dispatcher;
    private readonly TimeProvider _clock;

    public OutboxWorker(OutboxDispatcher dispatcher, TimeProvider clock)
    {
        _dispatcher = dispatcher;
        _clock = clock;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Do not block host startup on the first sweep, even with a synchronous store.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _dispatcher.DrainAsync(stoppingToken);
                _dispatcher.Worker.Succeeded(_clock.GetUtcNow());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _dispatcher.Worker.Failed(_clock.GetUtcNow());
                OutboxLog.SweepFailed(_dispatcher.Logger, exception);
            }

            await _clock.Delay(_dispatcher.Settings.PollInterval, stoppingToken);
        }
    }
}
