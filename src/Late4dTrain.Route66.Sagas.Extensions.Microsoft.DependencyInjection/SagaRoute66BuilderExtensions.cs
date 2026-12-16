using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SagaRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseSagas reads, when there is one.
    public const string ConfigurationSection = "Sagas";

    // Registers sagas and the store that keeps their state. A saga handles the messages it maps however they arrive, so
    // those messages still need routes: through Direct, or from a broker. When AddRoute66 was given configuration,
    // the Sagas section can hold UnsentMessageResendInterval, HandledMessageIdsToKeep and a section for the store;
    // configureOptions, which registers the sagas, can change them.
    public static void UseSagas(this Route66Builder builder, Action<Route66SagaOptions> configureOptions)
    {
        var section = builder.Configuration?.GetSection(ConfigurationSection);
        var options = new Route66SagaOptions(builder, section);
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("UnsentMessageResendInterval", "HandledMessageIdsToKeep", "SqlServer", "PostgreSql", "MongoDb", "AzureTables");
            if (section.GetValue<TimeSpan?>("UnsentMessageResendInterval") is { } configuredResendInterval)
            {
                options.UnsentMessageResendInterval = configuredResendInterval;
            }

            if (section.GetValue<int?>("HandledMessageIdsToKeep") is { } handledMessageIdsToKeep)
            {
                options.HandledMessageIdsToKeep = handledMessageIdsToKeep;
            }
        }

        configureOptions(options);

        if (options.HandledMessageIdsToKeep < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.HandledMessageIdsToKeep), options.HandledMessageIdsToKeep, "A saga has to remember at least the last message it handled.");
        }

        // A sub-millisecond delay can complete synchronously. An unsupported delay can throw on
        // every iteration of the hosted service. Either would leave the resender in a tight loop.
        var resendInterval = options.UnsentMessageResendInterval;
        if (resendInterval < TimeSpan.FromMilliseconds(1) || resendInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(nameof(options.UnsentMessageResendInterval), resendInterval,
                "The saga resend interval must be between 1 and 4,294,967,294 milliseconds.");
        }

        // Resolve after all AddRoute66 calls so Named() and the final application source have taken effect.
        var historySize = options.HandledMessageIdsToKeep;
        builder.Services.TryAddSingleton(serviceProvider => new SagaSettings(
            historySize,
            serviceProvider.GetRequiredService<MessageEnvelopeFactory>().Source,
            serviceProvider.GetServices<RegisteredSaga>().Select(saga => saga.Name)));

        // Sends what sagas stored but couldn't send, while the host runs.
        builder.Services.TryAddSingleton(serviceProvider => new SagaUnsentMessageResender(
            serviceProvider.GetRequiredService<ISagaStateStore>(),
            serviceProvider.GetRequiredService<IRoute66Router>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResender>() ?? (ILogger)NullLogger.Instance,
            resendInterval,
            serviceProvider.GetRequiredService<SagaSettings>()));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SagaUnsentMessageResendService>(serviceProvider => new SagaUnsentMessageResendService(
            serviceProvider.GetRequiredService<SagaUnsentMessageResender>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResendService>() ?? (ILogger)NullLogger.Instance)));

        builder.AddRegistrationCheck(() =>
        {
            if (builder.Services.All(serviceDescriptor => serviceDescriptor.ServiceType != typeof(ISagaStateStore)))
            {
                throw new InvalidOperationException("Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.");
            }

            foreach (var check in options.RegistrationChecks)
            {
                check();
            }
        });
    }
}
