using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class RecoveryRoute66BuilderExtensions
{
    public static void UseRecovery(this Route66Builder builder, Action<Route66RecoveryOptions> configure)
    {
        var services = builder.Services;
        if (services.Any(x => x.ServiceType == typeof(IBrokerRecovery) || x.ServiceType == typeof(IRecoveryStore)))
            throw new InvalidOperationException("Register one recovery service per application.");
        var options = new Route66RecoveryOptions(builder.Configuration);
        configure(options);
        var policy = options.Policy.Snapshot();
        var registration = options.Registration;
        var volatileTest = options.AllowVolatile;
        builder.RequireSource();
        services.Add(registration);
        builder.RequireSingleton(registration);
        services.AddSingleton(sp => new RecoveryDispatcher(sp.GetRequiredService<IRecoveryStore>(),
            sp.GetServices<BrokerEndpoint>(), policy, sp.GetRequiredService<MessageEnvelopeFactory>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<Route66Metrics>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<RecoveryDispatcher>() ?? (ILogger)NullLogger.Instance, volatileTest));
        services.AddSingleton<IBrokerRecovery>(sp => sp.GetRequiredService<RecoveryDispatcher>());
        services.AddSingleton<IWorkerProbe>(sp => sp.GetRequiredService<RecoveryDispatcher>().Worker);
        services.AddSingleton<IWorkProbe>(sp => sp.GetRequiredService<RecoveryDispatcher>());
        services.AddSingleton<IHostedService>(sp => new RecoveryWorker(sp.GetRequiredService<RecoveryDispatcher>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, policy.PollInterval,
            sp.GetService<ILoggerFactory>()?.CreateLogger<RecoveryWorker>() ?? (ILogger)NullLogger.Instance));
    }
}

internal sealed class RecoveryWorker : BackgroundService
{
    private readonly RecoveryDispatcher _dispatcher;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _interval;
    private readonly ILogger _logger;

    public RecoveryWorker(RecoveryDispatcher dispatcher, TimeProvider clock, TimeSpan interval, ILogger logger)
    {
        _dispatcher = dispatcher;
        _clock = clock;
        _interval = interval;
        _logger = logger;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _dispatcher.InitializeAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
            catch (Exception)
            {
                _dispatcher.Worker.Failed(_clock.GetUtcNow());
                _logger.LogError("Recovery sweep failed. Inspect storage connectivity and pending leases before retrying.");
            }
            await _clock.Delay(_interval, stoppingToken);
        }
    }
}
