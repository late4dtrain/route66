using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class OutboxRoute66BuilderExtensions
{
    public static void UseOutbox(this Route66Builder builder, Action<Route66OutboxOptions> configure)
    {
        var services = builder.Services;
        var options = new Route66OutboxOptions(builder);
        var section = builder.Configuration?.GetSection("Outbox");
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("Store", "Cleanup", "PollInterval", "RetryDelay", "LeaseDuration", "Retention", "BatchSize",
                "ProducerOnly", "EnableProducers", "MaxDeliveryAttempts", "MaxDeliveryAge", "DeliveryTimeout");
            section.Bind(options);
            options.Cleanup = CleanupOptions.Read(section);
            options.ProducerOnly = section.GetOptionalFlag("ProducerOnly");
            options.EnableProducers = section.GetOptionalFlag("EnableProducers");
        }

        configure(options);
        var cleanup = options.Cleanup?.Snapshot();
        if (options.ProducerOnly || options.EnableProducers || options.MaxDeliveryAttempts.HasValue)
        {
            builder.RequireSource();
        }
        if (options.MaxDeliveryAttempts.HasValue)
        {
            services.AddSingleton(provider => new OutboxRecovery(provider.GetRequiredService<OutboxDispatcher>()));
        }
        if (options.ProducerOnly || options.EnableProducers)
        {
            services.AddSingleton<IProducerOutbox>(provider => new ProducerOutbox(provider.GetRequiredService<OutboxDispatcher>()));
        }
        services.AddScoped(provider => new HandlerOutbox(provider.GetRequiredService<OutboxDispatcher>));
        var settings = options.RegisterStore();
        services.AddSingleton(settings);
        services.AddSingleton(provider => new OutboxDispatcher(
            provider.GetRequiredService<IOutboxStore>(),
            provider.GetRequiredService<OutboxSettings>(),
            provider.GetRequiredService<Route66Router>(),
            provider.GetRequiredService<MessageEnvelopeFactory>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<OutboxDispatcher>() ?? (ILogger)NullLogger.Instance,
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<Route66Metrics>()));
        if (!options.ProducerOnly)
        {
            services.AddScoped<IOutboxScheduler>(provider => provider.GetRequiredService<HandlerOutbox>());
        }
        services.AddScoped<IOutboxSessionAccessor>(provider => provider.GetRequiredService<HandlerOutbox>());
        services.AddScoped<IOutboxSession>(provider => provider.GetRequiredService<HandlerOutbox>());
        services.AddSingleton<IWorkerProbe>(provider => provider.GetRequiredService<OutboxDispatcher>().Worker);
        services.AddSingleton<IWorkProbe>(provider => provider.GetRequiredService<OutboxDispatcher>());
        services.AddSingleton<IHostedService>(provider => new OutboxWorker(
            provider.GetRequiredService<OutboxDispatcher>(), provider.GetService<TimeProvider>() ?? TimeProvider.System, cleanup));
    }
}
