using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;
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
            section.EnsureOnlyKnownSettings("UnsentMessageResendInterval", "HandledMessageIdsToKeep", "Store");
            if (section.GetValue<TimeSpan?>("UnsentMessageResendInterval") is { } configuredResendInterval)
            {
                options.ConfiguredInterval = configuredResendInterval;
            }

            if (section.GetValue<int?>("HandledMessageIdsToKeep") is { } handledMessageIdsToKeep)
            {
                options.ConfiguredHistorySize = handledMessageIdsToKeep;
            }
        }

        configureOptions(options);

        // Snapshot explicit choices separately from defaults. A mapping-only contribution must work
        // both before and after the call that supplies the store and settings.
        var previous = builder.Services.Where(d => d.ServiceType == typeof(SharedSettings))
            .Select(d => d.ImplementationInstance).OfType<SharedSettings>().SingleOrDefault();
        var settings = new SharedSettings(previous, options);
        var registration = ServiceDescriptor.Singleton(settings);
        builder.Services.Replace(registration);

        // Resolve after all AddRoute66 calls so Named() and the final application source have taken effect.
        builder.Services.TryAddSingleton(serviceProvider => new SagaSettings(
            serviceProvider.GetRequiredService<SharedSettings>().HistorySize ?? Route66SagaOptions.DefaultHistorySize,
            serviceProvider.GetRequiredService<MessageEnvelopeFactory>().Source,
            serviceProvider.GetServices<RegisteredSaga>().Select(saga => saga.Name),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetRequiredService<SharedSettings>().SendRetryPolicy,
            serviceProvider.GetService<Route66Metrics>(),
            serviceProvider.GetServices<RegisteredSaga>().ToDictionary(saga => saga.Name, saga => saga.Mapping, StringComparer.Ordinal),
            Contracts(serviceProvider),
            serviceProvider.GetRequiredService<SharedSettings>().ResendInterval ?? Route66SagaOptions.DefaultResendInterval,
            DeadlinePolicy(serviceProvider), ReadLimits(serviceProvider)));

        if (previous is null)
        {
            builder.Services.AddSingleton<IWorkerProbe>(sp => sp.GetRequiredService<SagaSettings>().Worker);
            builder.Services.AddSingleton<IWorkProbe>(sp => sp.GetRequiredService<SagaRecoveryOperations>());
        }

        // Sends what sagas stored but couldn't send, while the host runs.
        builder.Services.TryAddSingleton(serviceProvider => new SagaUnsentMessageResender(
            serviceProvider.GetRequiredService<ISagaStateStore>(),
            serviceProvider.GetRequiredService<IRoute66Router>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResender>() ?? (ILogger)NullLogger.Instance,
            serviceProvider.GetRequiredService<SharedSettings>().ResendInterval ?? Route66SagaOptions.DefaultResendInterval,
            serviceProvider.GetRequiredService<SagaSettings>()));
        builder.Services.TryAddSingleton(serviceProvider => new SagaRecoveryOperations(
            serviceProvider.GetRequiredService<ISagaStateStore>(),
            serviceProvider.GetRequiredService<SagaSettings>(),
            serviceProvider.GetRequiredService<SagaUnsentMessageResender>(),
            serviceProvider.GetServices<SagaDeadlineHandler>(),
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaRecoveryOperations>() ?? (ILogger)NullLogger.Instance));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SagaUnsentMessageResendService>(serviceProvider => new SagaUnsentMessageResendService(
            serviceProvider.GetRequiredService<SagaUnsentMessageResender>(),
            serviceProvider.GetRequiredService<SagaRecoveryOperations>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResendService>() ?? (ILogger)NullLogger.Instance)));

        builder.AddRegistrationCheck(() =>
        {
            // A later UseSagas can replace this snapshot with one that corrects configured values.
            if (builder.Services.Contains(registration))
            {
                settings.Validate();
            }

            // Mapping-only contributions can share a singleton already on the collection.
            var store = options.StoreRegistration ?? builder.Services.FirstOrDefault(d =>
                !d.IsKeyedService && d.ServiceType == typeof(ISagaStateStore));
            if (store is null)
            {
                throw new InvalidOperationException("Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.");
            }

            builder.RequireSingleton(store);

            foreach (var check in options.RegistrationChecks)
            {
                check();
            }
        });
    }

    private static SagaReadLimits? ReadLimits(IServiceProvider provider)
    {
        var limits = provider.GetRequiredService<SharedSettings>().ReadLimits;
        if (limits is not null && provider.GetRequiredService<ISagaStateStore>() is not ISagaPageQuery)
            throw new InvalidOperationException("ReadLimits requires an ISagaPageQuery store.");
        return limits;
    }

    private static SagaDeadlinePolicy? DeadlinePolicy(IServiceProvider provider)
    {
        var policy = provider.GetRequiredService<SharedSettings>().DeadlinePolicy;
        if (policy is not null && provider.GetRequiredService<ISagaStateStore>() is not ISagaMaintenanceQuery)
            throw new InvalidOperationException("DeadlinePolicy requires an ISagaMaintenanceQuery store.");
        return policy;
    }

    private static SagaContracts Contracts(IServiceProvider provider)
    {
        var contracts = new SagaContracts(provider.GetRequiredService<MessageEnvelopeFactory>().TypeNames);
        foreach (var alias in provider.GetServices<SagaContractAlias>())
        {
            contracts.Add(alias, provider.GetRequiredService<IRoute66Router>() as IOutgoingRouteCatalog,
                provider.GetServices<SagaDeadlineHandler>());
        }
        return contracts;
    }

    private sealed class SharedSettings
    {
        public SharedSettings(SharedSettings? previous, Route66SagaOptions options)
        {
            if (previous?.SendRetryPolicy is not null && options.SendRetryPolicy is not null &&
                !ReferenceEquals(previous.SendRetryPolicy, options.SendRetryPolicy))
            {
                throw new InvalidOperationException("Configure a single SendRetryPolicy across UseSagas calls.");
            }
            SendRetryPolicy = options.SendRetryPolicy ?? previous?.SendRetryPolicy;
            if (previous?.DeadlinePolicy is not null && options.DeadlinePolicy is not null &&
                !ReferenceEquals(previous.DeadlinePolicy, options.DeadlinePolicy))
                throw new InvalidOperationException("Configure a single DeadlinePolicy across UseSagas calls.");
            DeadlinePolicy = options.DeadlinePolicy ?? previous?.DeadlinePolicy;
            if (previous?.ReadLimits is not null && options.ReadLimits is not null &&
                !ReferenceEquals(previous.ReadLimits, options.ReadLimits))
                throw new InvalidOperationException("Configure a single ReadLimits policy across UseSagas calls.");
            ReadLimits = options.ReadLimits ?? previous?.ReadLimits;
            _history = Merge(previous?._history, options.HistorySize, nameof(options.HandledMessageIdsToKeep));
            _interval = Merge(previous?._interval, options.ResendInterval, nameof(options.UnsentMessageResendInterval));
            HistorySize = _history ?? Merge(previous?.HistorySize, options.ConfiguredHistorySize, nameof(options.HandledMessageIdsToKeep));
            ResendInterval = _interval ?? Merge(previous?.ResendInterval, options.ConfiguredInterval, nameof(options.UnsentMessageResendInterval));
        }

        private readonly int? _history;
        private readonly TimeSpan? _interval;
        public int? HistorySize { get; }
        public TimeSpan? ResendInterval { get; }
        public SagaSendRetryPolicy? SendRetryPolicy { get; }
        public SagaDeadlinePolicy? DeadlinePolicy { get; }
        public SagaReadLimits? ReadLimits { get; }

        public void Validate()
        {
            if (HistorySize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Route66SagaOptions.HandledMessageIdsToKeep), HistorySize,
                    "A saga has to remember at least the last message it handled.");
            }

            // A sub-millisecond delay can complete synchronously. An unsupported delay can throw on
            // every iteration of the hosted service. Either would leave the resender in a tight loop.
            if (ResendInterval < TimeSpan.FromMilliseconds(1) || ResendInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            {
                throw new ArgumentOutOfRangeException(nameof(Route66SagaOptions.UnsentMessageResendInterval), ResendInterval,
                    "The saga resend interval must be between 1 and 4,294,967,294 milliseconds.");
            }
        }

        private static T? Merge<T>(T? previous, T? value, string name) where T : struct
        {
            if (previous.HasValue && value.HasValue && !previous.Equals(value))
            {
                throw new InvalidOperationException($"Conflicting Sagas:{name} settings across UseSagas calls.");
            }

            return value ?? previous;
        }
    }
}
