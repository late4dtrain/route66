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
        where TPolicy : class, IHandlerExecutionPolicy
    {
        name ??= typeof(TPolicy).Name;
        var services = builder.Services;
        var selection = new HashSet<Type>(contracts);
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
            if (existing.Contracts.Count == 0 || selection.Count == 0 || selection.Overlaps(existing.Contracts))
            {
                throw new InvalidOperationException($"{existing.Name} and {name} require disjoint For<T>() selections.");
            }
        }

        services.TryAddScoped<TPolicy>();
        services.AddSingleton(new Registration(name, selection, sp => sp.GetRequiredService<TPolicy>(),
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
            if (registration.Contracts.Count == 0)
            {
                fallback = registration;
            }

            foreach (var contract in registration.Contracts)
            {
                selected.Add(contract, registration);
            }
        }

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
        public Registration(string name, HashSet<Type> contracts, Func<IServiceProvider, IHandlerExecutionPolicy> resolve,
            bool cache, bool defer, bool probePreviousOwnership)
        {
            Name = name;
            Contracts = contracts;
            ProbePreviousOwnership = probePreviousOwnership;
            Ordinary = new ExecutionPolicy(resolve, cache, defer, false, probePreviousOwnership);
            Factory = new ExecutionPolicy(resolve, cache, defer, false, probePreviousOwnership, inspectCommandFactory: true);
            Inspect = new ExecutionPolicy(resolve, cache, false, false, probePreviousOwnership);
            WithRecovery = new ExecutionPolicy(resolve, false, false, true);
        }

        public string Name { get; }
        public HashSet<Type> Contracts { get; }
        public bool ProbePreviousOwnership { get; }
        public ExecutionPolicy Ordinary { get; }
        public ExecutionPolicy Factory { get; }
        public ExecutionPolicy Inspect { get; }
        public ExecutionPolicy WithRecovery { get; }
    }
}
