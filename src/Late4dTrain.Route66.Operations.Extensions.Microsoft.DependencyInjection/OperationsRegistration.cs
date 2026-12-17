using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

public static class OperationsRegistration
{
    /// <summary>Observe selected components and register tagged health checks. Does not map HTTP endpoints.</summary>
    public static IServiceCollection AddRoute66Operations(this IServiceCollection services, string owner,
        Action<OperationsOptions>? configure = null)
    {
        if (services.Any(d => d.ServiceType == typeof(IOperationsMonitor)))
            throw new InvalidOperationException("Configure Route66 operations once per service provider.");
        var options = new OperationsOptions(owner);
        configure?.Invoke(options);
        var settings = options.Snapshot();
        services.AddLogging();
        services.AddMetrics();
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton(sp => new Route66Metrics(sp.GetService<IMeterFactory>()));
        services.AddSingleton(sp =>
        {
            var clock = sp.GetRequiredService<TimeProvider>();
            var monitor = new OperationsMonitor(settings, clock,
                settings.Sources.Any(s => s.Kind == ComponentKind.Receiver) ? sp.GetServices<IReceiverProbe>() : Array.Empty<IReceiverProbe>(),
                settings.Sources.Any(s => s.Kind == ComponentKind.Worker) ? sp.GetServices<IWorkerProbe>() : Array.Empty<IWorkerProbe>(),
                settings.Sources.Any(s => s.Kind == ComponentKind.Work) ? sp.GetServices<IWorkProbe>() : Array.Empty<IWorkProbe>());
            OperationsMetrics.Register(sp.GetRequiredService<Route66Metrics>().Meter, clock, monitor);
            return monitor;
        });
        services.AddSingleton<IOperationsMonitor>(sp => sp.GetRequiredService<OperationsMonitor>());
        services.AddSingleton<IHostedService>(sp => new OperationsPoller(settings, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<OperationsMonitor>(), sp.GetRequiredService<ILogger<OperationsPoller>>(), sp.GetService<IHostApplicationLifetime>()));
        services.AddHealthChecks()
            .AddCheck<Liveness>("route66.live", tags: new[] { "live" })
            .AddCheck<Readiness>("route66.ready", tags: new[] { "ready" });
        return services;
    }

    private sealed class Liveness : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(HealthCheckResult.Healthy());
        }
    }

    private sealed class Readiness : IHealthCheck
    {
        private readonly OperationsMonitor _monitor;
        public Readiness(OperationsMonitor monitor) => _monitor = monitor;

        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_monitor.Stopping) return Task.FromResult(HealthCheckResult.Unhealthy("shutdown"));
            var samples = _monitor.Read();
            var data = samples.ToDictionary(s => s.Alias, s => (object)new
            {
                Status = s.Status.ToString(),
                Availability = s.Availability.ToString(),
                s.Reason,
                s.ObservedAt,
                s.ChangedAt
            });
            var status = HealthStatus.Healthy;
            foreach (var item in samples)
            {
                if (item.Status == ComponentStatus.Healthy) continue;
                if (item.Required && item.Status is ComponentStatus.Unhealthy or ComponentStatus.Unknown)
                {
                    status = HealthStatus.Unhealthy;
                    break;
                }
                status = HealthStatus.Degraded;
            }
            return Task.FromResult(new HealthCheckResult(status, data: data));
        }
    }
}
