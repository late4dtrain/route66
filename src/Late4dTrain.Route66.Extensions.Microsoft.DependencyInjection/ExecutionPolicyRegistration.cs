using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ExecutionPolicyRegistration
{
    /// <summary>An empty selection covers all commands and events. Selections must be disjoint.</summary>
    public static void AddExecutionPolicy<TPolicy>(this Route66Builder builder, IEnumerable<Type> contracts,
        bool useBrokerCache = false, bool deferCommandActivation = false, string? name = null)
        where TPolicy : class, IHandlerExecutionPolicy =>
        builder.AddExecutionPolicy<TPolicy>(contracts, useBrokerCache, deferCommandActivation, name, probePreviousOwnership: false);

    /// <summary>Enable read-only probes after the last ordinary handler or decorator has been removed.</summary>
    public static void AddExecutionPolicy<TPolicy>(this Route66Builder builder, IEnumerable<Type> contracts,
        bool useBrokerCache, bool deferCommandActivation, string? name, bool probePreviousOwnership)
        where TPolicy : class, IHandlerExecutionPolicy =>
        builder.AddExecutionPolicy<TPolicy>(contracts, Array.Empty<(string, Type?)>(), useBrokerCache,
            deferCommandActivation, name, probePreviousOwnership);

    public static void AddExecutionPolicy<TPolicy>(this Route66Builder builder, IEnumerable<Type> contracts,
        IEnumerable<(string Name, Type? Type)> endpoints, bool useBrokerCache, bool deferCommandActivation,
        string? name, bool probePreviousOwnership)
        where TPolicy : class, IHandlerExecutionPolicy
    {
        name ??= typeof(TPolicy).Name;
        var services = builder.Services;
        var selection = new HashSet<Type>(contracts);
        var groups = endpoints.ToHashSet();
        foreach (var group in groups) builder.RequireEndpoint(group.Name, group.Type);
        if (selection.Any(t => !typeof(ICommand).IsAssignableFrom(t) && !typeof(IEvent).IsAssignableFrom(t)))
        {
            throw new ArgumentException("An execution policy requires command or event contracts.", nameof(contracts));
        }

        foreach (var existing in Registrations(services))
        {
            if (existing.Name == name)
            {
                throw new InvalidOperationException($"Configure {name} once per service collection.");
            }
            if (existing.IsDefault || selection.Count == 0 && groups.Count == 0 || selection.Overlaps(existing.Contracts))
            {
                throw new InvalidOperationException($"{existing.Name} and {name} require disjoint For<T>() selections.");
            }
        }

        services.TryAddScoped<TPolicy>();
        services.AddSingleton(new Registration(name, selection, groups, sp => sp.GetRequiredService<TPolicy>(),
            useBrokerCache, deferCommandActivation, probePreviousOwnership));
    }

    public static void AddDuplicateRecovery<T, TRecovery>(this Route66Builder builder)
        where T : IMessage where TRecovery : class, IDuplicateRecovery<T> =>
        builder.Services.AddTransient<IDuplicateRecovery<T>, TRecovery>();

    private static IEnumerable<Registration> Registrations(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(Registration)).Select(d => d.ImplementationInstance).OfType<Registration>();

    internal static void Freeze(IServiceCollection services)
    {
        var policies = Registrations(services).ToArray();
        if (policies.Length == 0)
        {
            return;
        }

        // Recovery mappings are stable. Actual subscribers must be resolved for each attempt.
        var recovery = services.Where(d => !d.IsKeyedService && d.ServiceType.IsConstructedGenericType
            && d.ServiceType.GetGenericTypeDefinition() == typeof(IDuplicateRecovery<>))
            .Select(d => d.ServiceType.GenericTypeArguments[0]).ToHashSet();
        // Keep the visible shape of each closed command registration, without retaining its factory or instance.
        var commands = new Dictionary<Type, CommandRegistration>();
        foreach (var descriptor in services.Where(d => !d.IsKeyedService && d.ServiceType.IsConstructedGenericType
            && d.ServiceType.GetGenericTypeDefinition() == typeof(ICommandHandler<>)))
        {
            var independent = descriptor.ImplementationInstance is IIndependentHandler ||
                typeof(IIndependentHandler).IsAssignableFrom(descriptor.ImplementationType) ||
                descriptor.ImplementationFactory is Func<IServiceProvider, IIndependentHandler>;
            commands[descriptor.ServiceType.GenericTypeArguments[0]] = independent ? CommandRegistration.Independent
                : descriptor.ImplementationFactory is null ? CommandRegistration.Ordinary : CommandRegistration.Factory;
        }
        var selected = new Dictionary<Type, Registration>();
        Registration? fallback = null;
        foreach (var registration in policies)
        {
            if (registration.IsDefault)
            {
                fallback = registration;
            }

            foreach (var contract in registration.Contracts)
            {
                selected.Add(contract, registration);
            }
        }

        var mapped = new Dictionary<(string, Type), ExecutionPolicy>();
        var scopedRecovery = services.Where(d => d.IsKeyedService && d.ServiceKey is string &&
            d.ServiceType.IsConstructedGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(IDuplicateRecovery<>))
            .Select(d => ((string)d.ServiceKey!, d.ServiceType.GenericTypeArguments[0])).ToHashSet();
        foreach (var group in EventEndpointRegistration.Groups(services))
        {
            var owners = policies.Where(p => p.IsDefault || p.Contracts.Contains(group.Contract) ||
                p.Groups.Contains((group.Name, null)) || p.Groups.Contains(group)).ToArray();
            if (owners.Length > 1)
                throw new InvalidOperationException($"Multiple transaction owners for {group.Contract.Name} on '{group.Name}'.");
            if (owners.Length == 1)
                mapped.Add(group, scopedRecovery.Contains(group) ? owners[0].WithRecovery : owners[0].Ordinary);
        }
        services.Replace(ServiceDescriptor.Singleton<EndpointExecutionPolicySelector>((name, type) =>
        {
            if (mapped.TryGetValue((name, type), out var policy)) return policy;
            // Custom transports can construct an EventEndpoint directly. An application-wide
            // owner still applies, but only recovery participants for this key may run.
            var owner = selected.GetValueOrDefault(type) ?? fallback;
            return scopedRecovery.Contains((name, type)) ? owner?.WithRecovery : owner?.Ordinary;
        }));

        services.Replace(ServiceDescriptor.Singleton<ExecutionPolicySelector>(contract =>
        {
            var registration = selected.TryGetValue(contract, out var specific) ? specific : fallback;
            if (registration is null || recovery.Contains(contract))
            {
                return registration?.WithRecovery;
            }
            if (!commands.TryGetValue(contract, out var command))
            {
                // Late and open generic commands can only be classified at resolution.
                return registration.ProbePreviousOwnership ? registration.Inspect : registration.Ordinary;
            }
            return command switch
            {
                CommandRegistration.Independent => registration.Inspect,
                CommandRegistration.Factory => registration.Factory,
                _ => registration.Ordinary
            };
        }));
    }

    private enum CommandRegistration { Ordinary, Independent, Factory }

    private sealed class Registration
    {
        public Registration(string name, HashSet<Type> contracts, HashSet<(string Name, Type? Type)> groups,
            Func<IServiceProvider, IHandlerExecutionPolicy> resolve,
            bool cache, bool defer, bool probePreviousOwnership)
        {
            Name = name;
            Contracts = contracts;
            Groups = groups;
            ProbePreviousOwnership = probePreviousOwnership;
            Ordinary = new ExecutionPolicy(resolve, cache, defer, false, probePreviousOwnership);
            Factory = new ExecutionPolicy(resolve, cache, defer, false, probePreviousOwnership, inspectCommandFactory: true);
            Inspect = new ExecutionPolicy(resolve, cache, false, false, probePreviousOwnership);
            WithRecovery = new ExecutionPolicy(resolve, false, false, true);
        }

        public string Name { get; }
        public HashSet<Type> Contracts { get; }
        public HashSet<(string Name, Type? Type)> Groups { get; }
        public bool IsDefault => Contracts.Count == 0 && Groups.Count == 0;
        public bool ProbePreviousOwnership { get; }
        public ExecutionPolicy Ordinary { get; }
        public ExecutionPolicy Factory { get; }
        public ExecutionPolicy Inspect { get; }
        public ExecutionPolicy WithRecovery { get; }
    }
}
