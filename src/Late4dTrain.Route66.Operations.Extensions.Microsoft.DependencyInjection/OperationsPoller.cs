using Late4dTrain.Route66.Operations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

internal sealed class OperationsPoller : BackgroundService
{
    private readonly OperationsOptions _options;
    private readonly TimeProvider _clock;
    private readonly OperationsMonitor _monitor;
    private readonly ILogger _logger;
    private readonly CancellationTokenRegistration _shutdown;

    public OperationsPoller(OperationsOptions options, TimeProvider clock, OperationsMonitor monitor, ILogger logger,
        IHostApplicationLifetime? lifetime)
    {
        _options = options;
        _clock = clock;
        _monitor = monitor;
        _logger = logger;
        _shutdown = lifetime?.ApplicationStopping.Register(monitor.Stop) ?? default;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var random = new Random();
        var unavailable = new HashSet<string>();
        while (!stoppingToken.IsCancellationRequested && !_monitor.Stopping)
        {
            var started = _clock.GetTimestamp();
            await _monitor.PollAsync(stoppingToken);
            foreach (var item in _monitor.Read())
            {
                if (item.Availability == Availability.Available)
                {
                    if (unavailable.Remove(item.Alias)) OperationsLog.Restored(_logger, item.Alias);
                }
                else if (unavailable.Add(item.Alias))
                    OperationsLog.Unavailable(_logger, item.Alias, item.Reason);
            }
            var factor = 1 + _options.JitterFraction * (2 * random.NextDouble() - 1);
            // The stale budget allows one probe timeout beyond the jittered start-to-start interval.
            var interval = TimeSpan.FromTicks((long)(_options.PollInterval.Ticks * factor));
            var remaining = interval - _clock.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero) await _clock.Delay(remaining, stoppingToken);
            else await Task.Yield();
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _monitor.Stop();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _monitor.Stop();
        _shutdown.Dispose();
        base.Dispose();
    }
}

internal static partial class OperationsLog
{
    [LoggerMessage(EventId = 9001, EventName = "ObservationUnavailable", Level = LogLevel.Warning,
        Message = "Observation unavailable for {Component} ({Reason}).")]
    public static partial void Unavailable(ILogger logger, string component, string reason);

    [LoggerMessage(EventId = 9002, EventName = "ObservationRestored", Level = LogLevel.Information,
        Message = "Observation restored for {Component}.")]
    public static partial void Restored(ILogger logger, string component);
}
