using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InboxRoute66BuilderExtensions
{
    /// <summary>Reserve incoming command and event IDs in the handler's business transaction. Outgoing work is immediate.</summary>
    public static void UseInbox(this Route66Builder builder, Action<Route66InboxOptions> configure)
    {
        var services = builder.Services;
        var options = new Route66InboxOptions(builder);
        var section = builder.Configuration?.GetSection("Inbox");
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("Store", "Cleanup", "Retention", "CleanupInterval", "BatchSize");
            section.Bind(options);
            options.Cleanup = CleanupOptions.Read(section);
        }

        configure(options);
        var cleanup = options.Cleanup?.Snapshot();
        var settings = options.RegisterStore();
        services.AddSingleton(settings);
        services.AddSingleton(provider => new InboxMaintenance(
            provider.GetRequiredService<IInboxStore>(), settings,
            provider.GetRequiredService<MessageEnvelopeFactory>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<InboxMaintenance>() ?? (ILogger)NullLogger.Instance,
            provider.GetService<TimeProvider>() ?? TimeProvider.System, provider.GetRequiredService<Route66Metrics>()));
        services.AddSingleton<IWorkerProbe>(provider => provider.GetRequiredService<InboxMaintenance>().Worker);
        services.AddSingleton<IWorkProbe>(provider => provider.GetRequiredService<InboxMaintenance>());
        services.AddScoped<IInboxSessionAccessor>(provider => provider.GetRequiredService<HandlerInbox>());
        services.AddScoped<IInboxSession>(provider => provider.GetRequiredService<HandlerInbox>());
        services.AddSingleton<IHostedService>(provider => new InboxCleanupService(
            provider.GetRequiredService<InboxMaintenance>(), provider.GetService<TimeProvider>() ?? TimeProvider.System, cleanup));
    }
}
