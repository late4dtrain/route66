using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Registration shared by event transports. Only application configuration can select the group.</summary>
public static class EventEndpointRegistration
{
    private sealed class Binding
    {
        public Binding(string name, Type[] types) => (Name, Types) = (name, types);
        public string Name { get; }
        public Type[] Types { get; }
    }

    private sealed class Configuration
    {
        public Dictionary<string, Binding> Bindings { get; } = new(StringComparer.Ordinal);
        public List<(string Name, Type? Contract)> Required { get; } = new();
        public Dictionary<(string Name, Type Contract), EventContract> Contracts { get; } = new();
        public Dictionary<(string Name, Type? Contract), RecoverabilityPolicy> Retries { get; } = new();
    }

    private sealed class Snapshot : Dictionary<string, EventEndpoint> { }

    internal static IEnumerable<(string Name, Type Contract)> Groups(IServiceCollection services)
    {
        var config = services.FirstOrDefault(d => d.ServiceType == typeof(Configuration))?.ImplementationInstance as Configuration;
        if (config is null) yield break;
        foreach (var binding in config.Bindings.Values)
            foreach (var type in binding.Types)
                yield return (binding.Name, type);
    }

    private static Configuration Configure(Route66Builder builder)
    {
        var current = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(Configuration));
        if (current is not null) return (Configuration)current.ImplementationInstance!;
        var configuration = new Configuration();
        builder.Services.AddSingleton(configuration);
        return configuration;
    }

    public static void RegisterEndpoint(this Route66Builder builder, string name, IEnumerable<Type> messageTypes)
    {
        var types = messageTypes.Distinct().ToArray();
        if (types.Length == 0) throw new InvalidOperationException("An event endpoint needs at least one event type.");
        foreach (var type in types) ReceivableMessages.EnsureEvent(type);
        Bind(builder, name, types);
    }

    public static void RegisterEndpointId(this Route66Builder builder, string id) => Bind(builder, id, Array.Empty<Type>());

    private static void Bind(Route66Builder builder, string name, Type[] types)
    {
        EventEndpoint.ValidateName(name);
        builder.RequireSource();
        if (!Configure(builder).Bindings.TryAdd(name, new Binding(name, types)))
            throw new InvalidOperationException($"Endpoint '{name}' is already bound to a receiver.");
    }

    public static void RequireEndpoint(this Route66Builder builder, string name, Type? contract)
    {
        if (contract is not null) ReceivableMessages.EnsureEvent(contract);
        Configure(builder).Required.Add((EventEndpoint.ValidateName(name), contract));
    }

    public static void EventContract<T>(this Route66Builder builder, string name, Action<EventContract<T>> configure)
        where T : IEvent
    {
        builder.RequireEndpoint(name, typeof(T));
        var contract = new EventContract<T>();
        configure(contract);
        if (!Configure(builder).Contracts.TryAdd((name, typeof(T)), contract.Snapshot()))
            throw new InvalidOperationException("Configure each event contract once per endpoint.");
    }

    public static void ObserveEvent<T, TObserver>(this Route66Builder builder, string name)
        where T : IEvent where TObserver : class, IEventObserver<T>
    {
        builder.RequireEndpoint(name, typeof(T));
        builder.Services.AddKeyedScoped<IEventObserver<T>, TObserver>(name);
    }

    public static void UseRecoverability<T>(this Route66Builder builder, string name, Action<RecoverabilityOptions> configure)
        where T : IEvent => SetRetry(builder, name, typeof(T), configure);

    public static void UseRecoverability(this Route66Builder builder, string name, Action<RecoverabilityOptions> configure) =>
        SetRetry(builder, name, null, configure);

    private static void SetRetry(Route66Builder builder, string name, Type? type, Action<RecoverabilityOptions> configure)
    {
        builder.RequireEndpoint(name, type);
        var options = new RecoverabilityOptions();
        configure(options);
        Configure(builder).Retries[(name, type)] = new RecoverabilityPolicy(options);
    }

    public static EventEndpoint GetEventEndpoint(this IServiceProvider provider, string name) =>
        provider.GetRequiredService<Snapshot>().TryGetValue(name, out var endpoint) ? endpoint :
            throw new InvalidOperationException($"No event receiver is registered for '{name}'.");

    internal static void Freeze(Route66Builder builder)
    {
        var config = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(Configuration))?.ImplementationInstance as Configuration;
        if (config is null) return;

        foreach (var requirement in config.Required)
        {
            if (!config.Bindings.TryGetValue(requirement.Name, out var binding) || binding.Types.Length == 0 ||
                requirement.Contract is not null && !binding.Types.Contains(requirement.Contract))
                throw new InvalidOperationException($"Missing event receiver or contract for endpoint '{requirement.Name}'.");
        }

        var snapshot = new Snapshot();
        var names = new MessageTypeNames(builder.MessageTypePrefix);
        foreach (var binding in config.Bindings.Values.Where(b => b.Types.Length != 0))
        {
            var contracts = config.Contracts.Where(x => x.Key.Name == binding.Name).Select(x => x.Value);
            var endpoint = new EventEndpoint(binding.Name, contracts);
            endpoint.Bind(binding.Types.ToDictionary(names.Get));
            snapshot.Add(binding.Name, endpoint);
        }
        builder.Services.Replace(ServiceDescriptor.Singleton(snapshot));
        if (config.Retries.Count == 0) return;
        var retries = config.Retries.ToDictionary(pair => pair.Key, pair => pair.Value);
        builder.Services.Replace(ServiceDescriptor.Singleton<EndpointRetrySelector>((name, type) =>
            retries.GetValueOrDefault((name, type)) ?? retries.GetValueOrDefault((name, null))));
    }
}
