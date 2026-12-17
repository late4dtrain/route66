using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Common registration rules for stores that own an entire handler group.</summary>
public abstract class HandlerStoreOptions<TStore> where TStore : class
{
    private readonly Route66Builder _builder;
    private readonly string _feature;
    private readonly HashSet<Type> _contracts = new();
    private readonly HashSet<(string Name, Type? Type)> _endpoints = new();
    private readonly HandlerStoreBuilder _store = new();
    private ServiceDescriptor? _registration;

    protected HandlerStoreOptions(Route66Builder builder, string feature)
    {
        _builder = builder;
        _feature = feature;
        StoreConfiguration = builder.Configuration?.GetSection(feature).GetSection("Store");
    }

    public IConfiguration? StoreConfiguration { get; }

    /// <summary>Select only this event at one named receiver.</summary>
    public void For<T>(string endpoint) where T : IEvent => SelectEndpoint(endpoint, typeof(T));

    /// <summary>Select every event on this receiver without selecting other receivers or Direct.</summary>
    public void ForEndpoint(string endpoint) => SelectEndpoint(endpoint, null);

    private void SelectEndpoint(string endpoint, Type? type)
    {
        _builder.RequireEndpoint(endpoint, type);
        if (_endpoints.Any(x => x.Name == endpoint && (x.Type is null || type is null || x.Type == type)))
            throw new InvalidOperationException($"Overlapping selections for '{endpoint}'.");
        _endpoints.Add((endpoint, type));
    }

    /// <summary>Omit this call to select all ordinary commands and events.</summary>
    public void For<T>() where T : IMessage
    {
        if (!typeof(ICommand).IsAssignableFrom(typeof(T)) && !typeof(IEvent).IsAssignableFrom(typeof(T)))
        {
            throw new ArgumentException($"{_feature} requires a command or event. {typeof(T).FullName} is neither.");
        }

        if (!_contracts.Add(typeof(T)))
        {
            throw new InvalidOperationException($"{_feature} already selects {typeof(T).FullName}.");
        }
    }

    /// <summary>The caller keeps ownership of an existing instance.</summary>
    public HandlerStoreBuilder UseStore(TStore store) =>
        Select(ServiceDescriptor.Singleton(store ?? throw new ArgumentNullException(nameof(store))));

    /// <summary>The provider owns the singleton returned by the factory.</summary>
    public HandlerStoreBuilder UseStore(Func<IServiceProvider, TStore> factory)
    {
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }
        return Select(ServiceDescriptor.Singleton<TStore>(sp =>
            factory(sp) ?? throw new InvalidOperationException($"The {typeof(TStore).Name} factory returned null.")));
    }

    public HandlerStoreBuilder UseStore<TImplementation>() where TImplementation : class, TStore =>
        Select(ServiceDescriptor.Singleton<TStore, TImplementation>());

    /// <summary>Register a session proxy which reads the active transaction inside a callback.</summary>
    public void AddSession<TSession, TProxy>() where TSession : class where TProxy : class, TSession =>
        _builder.Services.AddScoped<TSession, TProxy>();

    private HandlerStoreBuilder Select(ServiceDescriptor registration)
    {
        if (_registration is not null)
        {
            throw new InvalidOperationException($"Select exactly one {_feature.ToLowerInvariant()} store.");
        }
        _registration = registration;
        return _store;
    }

    protected bool Register<TPolicy>(bool useBrokerCache, bool deferCommandActivation)
        where TPolicy : class, IHandlerExecutionPolicy =>
        Register<TPolicy>(useBrokerCache, deferCommandActivation, probePreviousOwnership: false);

    protected bool Register<TPolicy>(bool useBrokerCache, bool deferCommandActivation, bool probePreviousOwnership)
        where TPolicy : class, IHandlerExecutionPolicy
        => RegisterStore(() => _builder.AddExecutionPolicy<TPolicy>(_contracts, _endpoints, useBrokerCache,
            deferCommandActivation, "Use" + _feature, probePreviousOwnership));

    /// <summary>Register the store without an incoming execution policy.</summary>
    protected bool RegisterStoreOnly()
    {
        if (_contracts.Count != 0 || _endpoints.Count != 0)
        {
            throw new InvalidOperationException($"Cannot select handler contracts when registering only the {_feature} store.");
        }
        return RegisterStore(null);
    }

    private bool RegisterStore(Action? registerPolicy)
    {
        if (_registration is null)
        {
            throw new InvalidOperationException($"Use{_feature} requires a store.");
        }
        if (_builder.Services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(TStore)))
        {
            throw new InvalidOperationException($"Configure Use{_feature} once per service collection.");
        }

        registerPolicy?.Invoke();
        _builder.Services.Add(_registration);
        _builder.RequireSingleton(_registration);
        return _store.Initialize;
    }
}

/// <summary>Opt in to lazy store initialization on first use or maintenance.</summary>
public sealed class HandlerStoreBuilder
{
    internal HandlerStoreBuilder() { }
    internal bool Initialize { get; private set; }

    public HandlerStoreBuilder EnsureCreated()
    {
        Initialize = true;
        return this;
    }
}
