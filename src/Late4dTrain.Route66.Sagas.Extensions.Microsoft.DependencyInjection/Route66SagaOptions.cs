using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66SagaOptions
{
    internal const int DefaultHistorySize = 100;
    internal static readonly TimeSpan DefaultResendInterval = SagaSettings.DefaultResendInterval;
    private readonly IServiceCollection _services;
    private readonly Route66Builder? _builder;

    public Route66SagaOptions(IServiceCollection services, IConfiguration? configuration = null)
    {
        _services = services;
        StoreConfiguration = configuration?.GetSection("Store");
    }

    internal Route66SagaOptions(Route66Builder builder, IConfiguration? configuration)
        : this(builder.Services, configuration)
    {
        _builder = builder;
        RegistrationChecks.Add(() => RegisteredSaga.EnsureUniqueNames(_services));
    }

    /// <summary>Settings for the selected provider, under Sagas:Store. No provider is activated by configuration alone.</summary>
    public IConfigurationSection? StoreConfiguration { get; }

    /// <summary>Opt in to durable deferral and quarantine of failed saga sends.</summary>
    public SagaSendRetryPolicy? SendRetryPolicy { get; set; }

    /// <summary>Override the execution and retry budgets for durable deadlines.</summary>
    public SagaDeadlinePolicy? DeadlinePolicy { get; set; }

    /// <summary>Limit each worker scan and inspection independently. Custom stores must implement ISagaPageQuery.</summary>
    public SagaReadLimits? ReadLimits { get; set; }

    /// <summary>Accept a withdrawn event wire name on a saved saga send or deadline.</summary>
    public void MapSavedEvent<T>(string oldWireName, Func<JsonElement, T>? convert = null) where T : IEvent =>
        Map(1, "event", oldWireName, convert);

    /// <summary>Accept a withdrawn command wire name on a saved saga send or deadline.</summary>
    public void MapSavedCommand<T>(string oldWireName, Func<JsonElement, T>? convert = null) where T : ICommand =>
        Map(1, "command", oldWireName, convert);

    /// <summary>Map a former CLR event name and assembly to the currently registered type.</summary>
    public void MapLegacyEvent<T>(string oldClrName, Func<JsonElement, T>? convert = null) where T : IEvent =>
        Map(0, "event", oldClrName, convert);

    /// <summary>Map a former CLR command name and assembly to the currently registered type.</summary>
    public void MapLegacyCommand<T>(string oldClrName, Func<JsonElement, T>? convert = null) where T : ICommand =>
        Map(0, "command", oldClrName, convert);

    private void Map<T>(int version, string kind, string name, Func<JsonElement, T>? convert) =>
        _services.AddSingleton(new SagaContractAlias(version, kind, name, typeof(T),
            convert is null ? null : data => convert(data)));

    internal List<Action> RegistrationChecks { get; } = new();
    internal ServiceDescriptor? StoreRegistration { get; private set; }
    internal TimeSpan? ConfiguredInterval { get; set; }
    internal int? ConfiguredHistorySize { get; set; }
    internal TimeSpan? ResendInterval { get; private set; }
    internal int? HistorySize { get; private set; }

    /// <summary>Time between sweeps and minimum age of pending sends. Defaults to 30 seconds.</summary>
    public TimeSpan UnsentMessageResendInterval
    {
        get => ResendInterval ?? ConfiguredInterval ?? DefaultResendInterval;
        set => ResendInterval = value;
    }

    /// <summary>Number of recent delivery keys to keep for each saga. Defaults to 100.</summary>
    public int HandledMessageIdsToKeep
    {
        get => HistorySize ?? ConfiguredHistorySize ?? DefaultHistorySize;
        set => HistorySize = value;
    }

    /// <summary>Bind and validate the keys supported by a provider's configuration overload.</summary>
    public void BindStoreSettings(object storeOptions, params string[] settings)
    {
        var section = StoreConfiguration ?? throw new InvalidOperationException(
            "Provide Sagas:Store settings through AddRoute66(configuration, ...) or configure the store in code.");
        section.EnsureOnlyKnownSettings(settings);
        section.Bind(storeOptions);
    }

    /// <summary>Use a process-local store for tests and local development.</summary>
    public SagaStoreBuilder UseInMemoryStore() => UseStore<InMemorySagaStateStore>();

    /// <summary>The caller owns the supplied store, including disposal.</summary>
    public SagaStoreBuilder UseStore(ISagaStateStore store) =>
        Register(ServiceDescriptor.Singleton(store ?? throw new ArgumentNullException(nameof(store))));

    /// <summary>The provider creates and owns a singleton store.</summary>
    public SagaStoreBuilder UseStore<TStore>() where TStore : class, ISagaStateStore =>
        Register(ServiceDescriptor.Singleton<ISagaStateStore, TStore>());

    /// <summary>The provider owns and disposes the singleton returned by this factory.</summary>
    public SagaStoreBuilder UseStore(Func<IServiceProvider, ISagaStateStore> createStore)
    {
        if (createStore is null)
        {
            throw new ArgumentNullException(nameof(createStore));
        }

        return Register(ServiceDescriptor.Singleton<ISagaStateStore>(provider =>
            createStore(provider) ?? throw new InvalidOperationException("The saga store factory returned null.")));
    }

    private SagaStoreBuilder Register(ServiceDescriptor descriptor)
    {
        if (StoreRegistration is not null ||
            _services.Any(item => !item.IsKeyedService && item.ServiceType == typeof(ISagaStateStore)))
        {
            throw new InvalidOperationException("Select one saga store per service collection. Additional UseSagas calls can add mappings.");
        }

        _services.Add(descriptor);
        StoreRegistration = descriptor;
        return new SagaStoreBuilder(_services);
    }

    // Registers TSaga, which implements the lifecycle handler interface matching each message mapping. TState is stored
    // as JSON, so it needs a parameterless constructor and public settable properties.
    public SagaRegistration<TSaga, TState> Add<TSaga, TState>()
        where TSaga : class
        where TState : class, new()
    {
        // Each adapter resolves one closed SagaDefinition from DI, regardless of the configured name.
        if (_services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(SagaDefinition<TSaga, TState>)))
        {
            throw new InvalidOperationException(
                $"Saga {typeof(TSaga).FullName} with state {typeof(TState).FullName} is already registered. Map all its messages in one Add call.");
        }

        var definition = new SagaDefinition<TSaga, TState>(typeof(TSaga).FullName!);
        _services.TryAddTransient<TSaga>();
        _services.AddSingleton(definition);
        _services.AddSingleton(new RegisteredSaga(typeof(TSaga), typeof(TState), () => definition.Name,
            () => (definition.Endpoint, definition.StateVersion)));
        RegistrationChecks.Add(() =>
        {
            if (!definition.HasStartingMessage)
            {
                throw new InvalidOperationException($"{typeof(TSaga).FullName} has no message it StartsWith, so it could never begin.");
            }

            foreach (var commandType in definition.MessageTypes.Where(typeof(ICommand).IsAssignableFrom))
            {
                _builder?.RequireCommandHandler(commandType);
            }

            if (definition.Endpoint is { } endpoint)
            {
                foreach (var contract in definition.MessageTypes)
                {
                    _builder?.RequireEndpoint(endpoint, contract);
                }
            }
        });

        var mapping = new SagaRegistration<TSaga, TState>(definition, _services);
        RegistrationChecks.Add(mapping.Complete);
        return mapping;
    }
}
