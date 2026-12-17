using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Recoverability;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

internal class Route66RouteRegistry
{
    private readonly Dictionary<Type, Func<IServiceProvider, ICommandTransport>> _commandRoutes = new();
    private readonly Dictionary<Type, Func<IServiceProvider, IEventTransport>> _eventRoutes = new();
    private readonly Dictionary<Type, Func<IServiceProvider, IQueryTransport>> _queryRoutes = new();

    // Keep only the contracts handled locally. An outgoing broker route alone needs no handler here.
    public HashSet<Type> RequiredCommandHandlers { get; } = new();
    public HashSet<(Type QueryType, Type ResultType)> RequiredQueryHandlers { get; } = new();
    public HashSet<ServiceDescriptor> RequiredSingletons { get; } = new();

    public Uri? Source { get; set; }
    public bool RequiresSource { get; set; }
    public string? MessageTypePrefix { get; set; }

    public RecoverabilityPolicy? DefaultPolicy { get; set; }
    public Dictionary<Type, RecoverabilityPolicy> ContractPolicies { get; } = new();

    public Func<Type, RecoverabilityPolicy?>? BuildPolicySelector()
    {
        var fallback = DefaultPolicy;
        if (fallback is null && ContractPolicies.Count == 0)
        {
            return null;
        }

        var policies = new Dictionary<Type, RecoverabilityPolicy>(ContractPolicies);
        return contract => policies.TryGetValue(contract, out var policy) ? policy : fallback;
    }

    public void AddCommandRoute(Type commandType, Func<IServiceProvider, ICommandTransport> transportFactory)
    {
        AddRoute(_commandRoutes, "command", commandType, transportFactory);
    }

    public void AddEventRoute(Type eventType, Func<IServiceProvider, IEventTransport> transportFactory)
    {
        AddRoute(_eventRoutes, "event", eventType, transportFactory);
    }

    public void AddQueryRoute(Type queryType, Func<IServiceProvider, IQueryTransport> transportFactory)
    {
        AddRoute(_queryRoutes, "query", queryType, transportFactory);
    }

    // Each completed AddRoute66 call publishes a new snapshot. Providers already built
    // retain their own descriptors even if none of their singletons have run yet.
    internal sealed class Snapshot
    {
        private readonly Dictionary<Type, Func<IServiceProvider, ICommandTransport>> _commands;
        private readonly Dictionary<Type, Func<IServiceProvider, IEventTransport>> _events;
        private readonly Dictionary<Type, Func<IServiceProvider, IQueryTransport>> _queries;
        private readonly Uri _source;
        private readonly string? _prefix;

        public Snapshot(Route66RouteRegistry routes)
        {
            if (routes.RequiresSource && string.IsNullOrWhiteSpace(routes.Source?.OriginalString))
            {
                throw new InvalidOperationException("A registered service requires an explicit, stable Route66 Source.");
            }
            _commands = new(routes._commandRoutes);
            _events = new(routes._eventRoutes);
            _queries = new(routes._queryRoutes);
            _source = routes.Source ?? DefaultSource();
            _prefix = routes.MessageTypePrefix;
            PolicyFor = routes.BuildPolicySelector();
        }

        public Func<Type, RecoverabilityPolicy?>? PolicyFor { get; }

        public Route66Router BuildRouter(IServiceProvider services) => new(
            CreateTransports(_commands, services),
            CreateTransports(_events, services),
            CreateTransports(_queries, services),
            services.GetService(typeof(TimeProvider)) as TimeProvider);

        public MessageEnvelopeFactory BuildEnvelopeFactory() => new(_source, new MessageTypeNames(_prefix));
    }

    private static Uri DefaultSource()
    {
        var applicationName = Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName;

        return new Uri(Uri.EscapeDataString(applicationName), UriKind.Relative);
    }

    private static void AddRoute<TTransport>(
        Dictionary<Type, Func<IServiceProvider, TTransport>> routes,
        string messageKind,
        Type messageType,
        Func<IServiceProvider, TTransport> transportFactory)
    {
        if (routes.ContainsKey(messageType))
        {
            throw new InvalidOperationException($"Multiple routes registered for {messageKind} type {messageType.FullName}. Exactly one route is required.");
        }

        routes.Add(messageType, transportFactory);
    }

    private static IReadOnlyDictionary<Type, TTransport> CreateTransports<TTransport>(
        Dictionary<Type, Func<IServiceProvider, TTransport>> routes,
        IServiceProvider serviceProvider)
    {
        return routes.ToDictionary(route => route.Key, route => route.Value(serviceProvider));
    }
}
