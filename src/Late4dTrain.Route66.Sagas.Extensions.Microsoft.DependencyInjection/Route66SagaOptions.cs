using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66SagaOptions
{
    private readonly IServiceCollection _services;
    private readonly Route66Builder? _builder;

    public Route66SagaOptions(IServiceCollection services, IConfiguration? configuration = null)
    {
        _services = services;
        Configuration = configuration;
    }

    internal Route66SagaOptions(Route66Builder builder, IConfiguration? configuration)
        : this(builder.Services, configuration)
    {
        _builder = builder;
        RegistrationChecks.Add(() => RegisteredSaga.EnsureUniqueNames(_services));
    }

    // The Sagas section of the configuration given to AddRoute66, such as Route66:Sagas; null without one. The durable
    // stores' Use…Store() methods read their settings from their subsections of it.
    public IConfiguration? Configuration { get; }

    internal List<Action> RegistrationChecks { get; } = new();

    // How often the resender looks for messages sagas stored but couldn't send, and how long such messages wait before it
    // sends them.
    public TimeSpan UnsentMessageResendInterval { get; set; } = TimeSpan.FromSeconds(30);

    // How many of the messages a saga handled most recently it remembers by ID, to skip one that is delivered again.
    public int HandledMessageIdsToKeep { get; set; } = 100;

    // For a durable store's Use…Store() without a connection string: binds the storeName subsection of Configuration, such
    // as Route66:Sagas:SqlServer, onto storeOptions. The subsection holds ConnectionString (required), EnsureCreated and
    // storeSettings. Returns whether EnsureCreated is set.
    public bool BindStoreSettings(string storeName, object storeOptions, params string[] storeSettings)
    {
        var section = Configuration?.GetSection(storeName) ?? throw new InvalidOperationException(
            $"A saga store's Use…Store() without a connection string reads the Sagas:{storeName} section of the configuration given to AddRoute66, " +
            "but AddRoute66 wasn't given any. Call AddRoute66(configuration.GetSection(\"Route66\"), …), or pass the store a connection string.");

        section.EnsureOnlyKnownSettings(new[] { "ConnectionString", "EnsureCreated" }.Concat(storeSettings).ToArray());
        section.GetRequiredSetting("ConnectionString");
        section.Bind(storeOptions);

        return section.GetValue<bool>("EnsureCreated");
    }

    // For tests and local development: state is lost when the application stops and isn't shared between its instances.
    public SagaStoreBuilder UseInMemoryStore()
    {
        return UseStore<InMemorySagaStateStore>();
    }

    // For a store of your own. The application has one saga store; the last one chosen wins.
    public SagaStoreBuilder UseStore<TStore>() where TStore : class, ISagaStateStore
    {
        _services.Replace(ServiceDescriptor.Singleton<ISagaStateStore, TStore>());
        return new SagaStoreBuilder(_services);
    }

    // For a store built from its own options; how the durable stores' Use… methods register themselves. The container
    // owns the store and disposes it.
    public SagaStoreBuilder UseStore(Func<IServiceProvider, ISagaStateStore> createStore)
    {
        _services.Replace(ServiceDescriptor.Singleton(createStore));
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
        _services.AddSingleton(new RegisteredSaga(typeof(TSaga), typeof(TState), () => definition.Name));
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
        });

        return new SagaRegistration<TSaga, TState>(definition, _services);
    }
}
