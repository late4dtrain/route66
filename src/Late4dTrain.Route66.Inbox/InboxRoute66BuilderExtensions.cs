using Late4dTrain.Route66.Handling;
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
        var options = new Route66InboxOptions(services);
        var section = builder.Configuration?.GetSection("Inbox");
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("EnsureCreated", "Retention", "CleanupInterval", "BatchSize");
            section.Bind(options);
        }

        configure(options);
        var factory = options.StoreFactory ?? throw new InvalidOperationException("UseInbox requires an inbox store.");
        var settings = new InboxSettings(options);
        HandlerReceipts.Register(services, options.Contracts, inbox: true);
        services.AddSingleton(settings);
        services.AddSingleton(factory);
        services.AddSingleton(provider => new InboxMaintenance(
            provider.GetRequiredService<IInboxStore>(), settings,
            provider.GetRequiredService<MessageEnvelopeFactory>(),
            provider.GetService<ILoggerFactory>()?.CreateLogger<InboxMaintenance>() ?? (ILogger)NullLogger.Instance));
        services.AddScoped<HandlerInbox>();
        services.AddScoped<IHandlerInbox>(provider => provider.GetRequiredService<HandlerInbox>());
        services.AddScoped<IInboxSession>(provider => provider.GetRequiredService<HandlerInbox>());
        services.AddSingleton<IHostedService>(provider => new InboxCleanupService(
            provider.GetRequiredService<InboxMaintenance>(), provider.GetService<TimeProvider>() ?? TimeProvider.System));
    }
}

internal sealed class InboxSettings
{
    public bool EnsureCreated { get; }
    public TimeSpan CleanupInterval { get; }
    public TimeSpan Retention { get; }
    public int BatchSize { get; }

    public InboxSettings(Route66InboxOptions options)
    {
        if (options.CleanupInterval < TimeSpan.FromMilliseconds(1) ||
            options.CleanupInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(options.CleanupInterval), options.CleanupInterval,
                "The inbox cleanup interval must be between 1 and 4,294,967,294 milliseconds.");
        }

        if (options.Retention < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options.Retention), options.Retention,
                "Keep completed receipts for at least one millisecond.");
        }

        BatchSize = options.BatchSize > 0 ? options.BatchSize : throw new ArgumentOutOfRangeException(nameof(options.BatchSize));
        EnsureCreated = options.EnsureCreated;
        CleanupInterval = options.CleanupInterval;
        Retention = options.Retention;
    }
}
