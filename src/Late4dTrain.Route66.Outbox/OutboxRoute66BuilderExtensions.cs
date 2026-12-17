using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Handling;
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
        if (services.Any(descriptor => descriptor.ServiceType == typeof(OutboxSettings)))
        {
            throw new InvalidOperationException("Configure UseOutbox once per service collection.");
        }

        var options = new Route66OutboxOptions(services);
        var section = builder.Configuration?.GetSection("Outbox");
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("EnsureCreated", "PollInterval", "RetryDelay", "LeaseDuration", "Retention", "BatchSize");
            section.Bind(options);
        }

        configure(options);
        var store = options.StoreRegistration ?? throw new InvalidOperationException("UseOutbox requires an outbox store.");
        var settings = new OutboxSettings(options);
        HandlerReceipts.Register(services, options.Contracts, inbox: false);
        services.AddSingleton(settings);
        services.Add(store);
        services.AddSingleton(provider => new OutboxDispatcher(
            provider.GetRequiredService<IOutboxStore>(),
            provider.GetRequiredService<OutboxSettings>(),
            provider.GetRequiredService<Route66Router>(),
            provider.GetRequiredService<MessageEnvelopeFactory>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<OutboxDispatcher>() ?? (ILogger)NullLogger.Instance));
        services.AddScoped(provider => new HandlerOutbox(settings, provider.GetRequiredService<OutboxDispatcher>));
        services.AddScoped<IHandlerOutbox>(provider => provider.GetRequiredService<HandlerOutbox>());
        services.AddScoped<IOutboxSession>(provider => provider.GetRequiredService<HandlerOutbox>());
        services.AddSingleton<IHostedService>(provider => new OutboxWorker(
            provider.GetRequiredService<OutboxDispatcher>(), provider.GetService<TimeProvider>() ?? TimeProvider.System));
    }
}
