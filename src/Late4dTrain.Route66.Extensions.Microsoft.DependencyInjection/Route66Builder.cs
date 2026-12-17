using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66Builder
{
    private static readonly Type[] HandlerInterfaces = { typeof(ICommandHandler<>), typeof(IEventHandler<>), typeof(IQueryHandler<,>) };

    private readonly Route66RouteRegistry _routes;
    private readonly List<Action> _handlerRegistrationSteps = new();
    private readonly List<Action> _configuredSteps = new();
    private readonly List<Action> _registrationChecks = new();
    private readonly List<Type> _requiredCommandHandlers = new();
    private readonly List<(Type QueryType, Type ResultType)> _requiredQueryHandlers = new();
    private readonly List<ServiceDescriptor> _requiredSingletons = new();
    private readonly List<Assembly> _messageTypeAssemblies = new();
    private Dictionary<string, List<Type>>? _messageTypesByName;
    private RecoverabilityOptions? _recoverability;

    internal Route66Builder(IServiceCollection services, Route66RouteRegistry routes, IConfiguration? configuration = null)
    {
        Services = services;
        _routes = routes;
        Configuration = configuration;
    }

    public IServiceCollection Services { get; }

    // The configuration section given to AddRoute66, such as "Route66"; null when it was configured in code only. Use…
    // methods that aren't given a connection string read their settings and routes from a subsection of it.
    public IConfiguration? Configuration { get; }

    // Identifies this application as the sender of its messages (the CloudEvents source), e.g.
    // new Uri("https://late4dtrain.com/dinners"). Defaults to the entry assembly's name. Shared by every AddRoute66 call.
    public Uri? Source
    {
        get => _routes.Source;
        set => _routes.Source = value;
    }

    /// <summary>Require an explicitly configured application identity when finalising the shared routes.</summary>
    public void RequireSource() => _routes.RequiresSource = true;

    // Names message types without a [MessageType] attribute as the prefix plus the class name in snake_case, e.g.
    // "com.late4dtrain" names DinnerIsReady "com.late4dtrain.dinner_is_ready". Without it, they're sent under their full
    // .NET name. Shared by every AddRoute66 call.
    public string? MessageTypePrefix
    {
        get => _routes.MessageTypePrefix;
        set => _routes.MessageTypePrefix = value;
    }

    /// <summary>Configure the default handler policy. Code can override settings from the Recoverability section.</summary>
    public void UseRecoverability(Action<RecoverabilityOptions>? configure = null)
    {
        _recoverability = new RecoverabilityOptions();
        var section = Configuration?.GetSection("Recoverability");
        if (section is not null)
        {
            section.EnsureOnlyKnownSettings("Enabled", "MaxRetries", "InitialDelay", "MaxDelay", "BackoffMultiplier", "JitterRatio", "OnExhaustion");
            section.Bind(_recoverability);
        }

        configure?.Invoke(_recoverability);
    }

    /// <summary>Replace the default policy for one exact handler contract. Start from independent defaults.</summary>
    public void UseRecoverability<TMessage>(Action<RecoverabilityOptions> configure) where TMessage : IMessage
    {
        var options = new RecoverabilityOptions();
        configure(options);
        _routes.ContractPolicies[typeof(TMessage)] = new RecoverabilityPolicy(options);
    }

    // Skips a received message this application has already handled within window. Brokers deliver at least once: a
    // message whose acknowledgement was lost, for instance when a connection dropped just after its handlers finished, is
    // delivered again under the same ID. Remembered in the registered IDistributedCache, which every instance of the
    // application shares: register one, such as AddStackExchangeRedisCache(…), or AddDistributedMemoryCache() for a
    // single instance. Direct messages are never delivered twice, so they aren't checked.
    public void RememberHandledMessages(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), window, "The time to remember handled messages for must be positive.");
        }

        Services.RemoveAll<IHandledMessageStore>();
        Services.AddSingleton<IHandledMessageStore>(serviceProvider => new DistributedCacheHandledMessageStore(
            serviceProvider.GetService<IDistributedCache>() ?? throw new InvalidOperationException(
                "RememberHandledMessages needs an IDistributedCache. Register one, such as AddStackExchangeRedisCache(…), or AddDistributedMemoryCache() for a single instance."),
            serviceProvider.GetRequiredService<MessageEnvelopeFactory>().Source,
            window));
    }

    // Runs check once this AddRoute66 call's configuration has finished, so the order of the Use… calls inside it doesn't
    // matter: a saga registered after the transport that routes its messages still counts as their handler.
    public void AddRegistrationCheck(Action check)
    {
        _registrationChecks.Add(check);
    }

    public void RequireCommandHandler(Type commandType) => _requiredCommandHandlers.Add(commandType);

    public void RequireQueryHandler(Type queryType, Type resultType) => _requiredQueryHandlers.Add((queryType, resultType));

    /// <summary>Require this exact singleton to remain the only unkeyed registration of its type across AddRoute66 calls.</summary>
    public void RequireSingleton(ServiceDescriptor registration) =>
        _requiredSingletons.Add(registration ?? throw new ArgumentNullException(nameof(registration)));

    // Runs step once this AddRoute66 call's configure callback has finished, before the registration checks: for setup that
    // has to see all of it, such as configured routes, whose message type names depend on the final MessageTypePrefix.
    public void WhenConfigured(Action step)
    {
        _configuredSteps.Add(step);
    }

    // Materialize fluent handler declarations before configured routes look up message types by name.
    public void WhenRegisteringHandlers(Action step)
    {
        _handlerRegistrationSteps.Add(step);
    }

    // Lets configured routes name the message types in these assemblies, such as a shared contracts assembly. Types with
    // registered handlers, and those in the entry assembly, can always be named.
    public void AddMessageTypesFrom(params Assembly[] assemblies)
    {
        _messageTypeAssemblies.AddRange(assemblies);
    }

    // The message type a configured route names: by its name on the wire, the CloudEvents type ([MessageType], or the
    // prefix and class name, or the full .NET name). Looked up among the types with registered handlers, the entry
    // assembly's, and those of AddMessageTypesFrom or MessageTypeAssemblies. Call it from a WhenConfigured step;
    // settingPath names the setting in the error when nothing has that name.
    public Type GetMessageType(string messageTypeName, string settingPath)
    {
        _messageTypesByName ??= NameMessageTypes();
        if (!_messageTypesByName.TryGetValue(messageTypeName, out var messageTypes))
        {
            throw new InvalidOperationException(
                $"{settingPath} is \"{messageTypeName}\", but no message type has that name. Configured routes name a message type by its CloudEvents type: " +
                "its [MessageType], the MessageTypePrefix and its class name in snake_case, or its full .NET name. It has to have a registered handler, " +
                "be in the entry assembly, or be in an assembly listed in MessageTypeAssemblies or added with AddMessageTypesFrom.");
        }

        if (messageTypes.Count > 1)
        {
            throw new InvalidOperationException(
                $"{settingPath} is \"{messageTypeName}\", which names more than one message type: {string.Join(", ", messageTypes.Select(type => type.FullName))}. Give each its own name with [MessageType].");
        }

        return messageTypes[0];
    }

    internal void Finish()
    {
        if (_recoverability is null && Configuration?.GetSection("Recoverability").Exists() == true)
        {
            UseRecoverability();
        }

        if (_recoverability is not null)
        {
            _routes.DefaultPolicy = new RecoverabilityPolicy(_recoverability);
        }

        foreach (var step in _handlerRegistrationSteps)
        {
            step();
        }

        // A step can add further steps and checks, such as the receive routes a configured transport registers.
        for (var index = 0; index < _configuredSteps.Count; index++)
        {
            _configuredSteps[index]();
        }

        foreach (var check in _registrationChecks)
        {
            check();
        }

        // A nested AddRoute66 can finish before this call has registered its fluent handlers.
        // Share this call's requirements only once all its registration steps have run.
        _routes.RequiredCommandHandlers.UnionWith(_requiredCommandHandlers);
        _routes.RequiredQueryHandlers.UnionWith(_requiredQueryHandlers);
        _routes.RequiredSingletons.UnionWith(_requiredSingletons);

        // A later AddRoute66 can add a handler for an earlier route. Recheck those contracts without
        // keeping or rerunning configuration callbacks from earlier calls.
        foreach (var commandType in _routes.RequiredCommandHandlers)
        {
            HandlerRegistrationChecks.EnsureExactlyOneCommandHandler(Services, commandType);
        }

        foreach (var (queryType, resultType) in _routes.RequiredQueryHandlers)
        {
            HandlerRegistrationChecks.EnsureExactlyOneQueryHandler(Services, queryType, resultType);
        }

        // Check descriptor identity as well as count. Replace can silently change the singleton.
        foreach (var required in _routes.RequiredSingletons)
        {
            var registrations = Services.Where(d => !d.IsKeyedService && d.ServiceType == required.ServiceType).ToArray();
            if (registrations.Length != 1 || registrations[0] != required || required.Lifetime != ServiceLifetime.Singleton)
            {
                throw new InvalidOperationException($"Keep exactly one selected singleton registration for {required.ServiceType.FullName}.");
            }
        }

        EventEndpointRegistration.Freeze(this);
        ExecutionPolicyRegistration.Freeze(Services);
        Services.Replace(ServiceDescriptor.Singleton(new Route66RouteRegistry.Snapshot(_routes)));
    }

    private Dictionary<string, List<Type>> NameMessageTypes()
    {
        var handledTypes = Services
            .Select(serviceDescriptor => serviceDescriptor.ServiceType)
            .Where(serviceType => serviceType.IsGenericType && HandlerInterfaces.Contains(serviceType.GetGenericTypeDefinition()))
            .Select(serviceType => serviceType.GetGenericArguments()[0]);

        var assemblies = _messageTypeAssemblies.ToList();
        if (Assembly.GetEntryAssembly() is { } entryAssembly)
        {
            assemblies.Add(entryAssembly);
        }

        // Unrelated types that share a name only matter if a route names it.
        var names = new MessageTypeNames(MessageTypePrefix);
        return handledTypes
            .Concat(assemblies.Distinct().SelectMany(MessageTypesIn))
            .Distinct()
            .GroupBy(names.GetDeclaredName)
            .ToDictionary(sameName => sameName.Key, sameName => sameName.ToList());
    }

    private static IEnumerable<Type> MessageTypesIn(Assembly assembly)
    {
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types;
        }

        return types.OfType<Type>().Where(type =>
            typeof(IMessage).IsAssignableFrom(type) && !type.IsAbstract && !type.IsInterface && !type.ContainsGenericParameters);
    }

    // Each transport factory runs once, when the router is first resolved.
    public void AddCommandRoute(Type commandType, Func<IServiceProvider, ICommandTransport> transportFactory)
    {
        _routes.AddCommandRoute(commandType, transportFactory);
    }

    public void AddEventRoute(Type eventType, Func<IServiceProvider, IEventTransport> transportFactory)
    {
        _routes.AddEventRoute(eventType, transportFactory);
    }

    public void AddQueryRoute(Type queryType, Func<IServiceProvider, IQueryTransport> transportFactory)
    {
        _routes.AddQueryRoute(queryType, transportFactory);
    }
}
