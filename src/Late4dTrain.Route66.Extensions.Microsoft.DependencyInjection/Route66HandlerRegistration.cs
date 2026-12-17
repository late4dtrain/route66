using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

// Shared by Direct and broker route builders: each fluent declaration registers handlers against one closed message contract.
public sealed class Route66HandlerRegistration
{
    private readonly List<(Type Type, Func<IServiceProvider, object>? Factory)> _handlers = new();
    private readonly Type _handlerServiceType;
    private bool _completed;

    public Route66HandlerRegistration(Type messageType)
    {
        ReceivableMessages.EnsureReceivable(messageType);
        MessageType = messageType;
        _handlerServiceType = GetServiceType(messageType);
    }

    public Route66HandlerRegistration(Type messageType, Type handlerServiceType)
    {
        ReceivableMessages.EnsureReceivable(messageType);
        if (!IsHandlerContract(messageType, handlerServiceType))
        {
            throw new InvalidOperationException($"{handlerServiceType} is not a handler contract for {messageType.FullName}.");
        }

        MessageType = messageType;
        _handlerServiceType = handlerServiceType;
    }

    public Type MessageType { get; }

    public bool RequiresHandler { get; private set; }
    public string? EndpointName { get; private set; }

    public void Endpoint(string name)
    {
        if (_completed || EndpointName is not null)
            throw new InvalidOperationException("Select the event endpoint once before completing the route.");
        ReceivableMessages.EnsureEvent(MessageType);
        EndpointName = EventEndpoint.ValidateName(name);
    }

    public void WithHandler<THandler>(Func<IServiceProvider, THandler> factory) where THandler : class
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        if (_completed || !_handlerServiceType.IsAssignableFrom(typeof(THandler)))
            throw new InvalidOperationException("The handler factory must implement this open route's handler contract.");
        _handlers.Add((typeof(THandler), factory));
    }

    /// <summary>Require a subscriber on this event's incoming route, including DI-only subscribers.</summary>
    public void RequireHandler()
    {
        if (_completed)
        {
            throw new InvalidOperationException($"The handler registration for {MessageType.Name} is complete.");
        }

        ReceivableMessages.EnsureEvent(MessageType);
        RequiresHandler = true;
    }

    /// <summary>Freeze a single handler requirement per contract for one physical receiver.</summary>
    public static Type[] RequiredEvents(IEnumerable<(Type MessageType, bool RequireHandler)> routes)
    {
        var required = new List<Type>();
        foreach (var group in routes.GroupBy(route => route.MessageType))
        {
            if (!group.Any(route => route.RequireHandler))
            {
                continue;
            }

            ReceivableMessages.EnsureEvent(group.Key);
            if (group.Any(route => !route.RequireHandler))
            {
                throw new InvalidOperationException($"Conflicting RequireHandler settings for {group.Key.FullName} on the same receiver.");
            }
            required.Add(group.Key);
        }

        return required.ToArray();
    }

    internal Type HandlerServiceType => _handlerServiceType;

    public void WithHandler<THandler>() where THandler : class
    {
        if (_completed)
        {
            throw new InvalidOperationException($"The handler registration for {MessageType.Name} is complete and cannot accept another handler.");
        }

        var handlerType = typeof(THandler);
        var serviceType = _handlerServiceType;
        if (handlerType.IsAbstract || handlerType.ContainsGenericParameters || !serviceType.IsAssignableFrom(handlerType))
        {
            throw new InvalidOperationException($"{handlerType.FullName} must be a concrete, closed implementation of {serviceType} to handle {MessageType.FullName}.");
        }

        _handlers.Add((handlerType, null));
    }

    public void Complete() => _completed = true;

    private Route66HandlerRegistration(Route66HandlerRegistration source)
    {
        MessageType = source.MessageType;
        _handlerServiceType = source._handlerServiceType;
        _completed = source._completed;
        RequiresHandler = source.RequiresHandler;
        EndpointName = source.EndpointName;
        _handlers.AddRange(source._handlers);
    }

    /// <summary>Copy the handlers and source selection together for deferred registration.</summary>
    public Route66HandlerRegistration Snapshot() => new(this);

    public static void RegisterAll(IServiceCollection services, IEnumerable<Route66HandlerRegistration> registrations)
    {
        var completed = registrations.ToList();
        foreach (var registration in completed)
        {
            if (!registration._completed && registration.EndpointName is not null)
                throw new InvalidOperationException("An event endpoint needs a source. Call From(...).");
            if (!registration._completed && registration.RequiresHandler)
            {
                throw new InvalidOperationException($"Receive<{registration.MessageType.Name}>().RequireHandler() needs a source. Call From(...).");
            }

            if (!registration._completed && registration._handlers.Count > 0)
            {
                throw new InvalidOperationException($"Receive<{registration.MessageType.Name}>().WithHandler(...) needs a source: call From(...).");
            }
        }

        foreach (var registration in completed.Where(registration => registration._completed))
        {
            var serviceType = registration.HandlerServiceType;
            foreach (var (handlerType, factory) in registration._handlers)
            {
                if (registration.EndpointName is { } key)
                {
                    if (factory is not null)
                        services.AddKeyedTransient(serviceType, key, (sp, _) => factory(sp));
                    else if (!services.Any(d => d.ServiceType == serviceType && d.IsKeyedService &&
                        Equals(d.ServiceKey, key) && d.KeyedImplementationType == handlerType))
                        services.AddKeyedTransient(serviceType, key, handlerType);
                    continue;
                }
                if (factory is not null)
                {
                    services.AddTransient(serviceType, factory);
                    continue;
                }
                // Keep a pre-existing typed registration and its lifetime. Do not hide distinct handlers.
                if (!services.Any(descriptor => descriptor.ServiceType == serviceType
                    && !descriptor.IsKeyedService
                    && descriptor.ImplementationType == handlerType))
                {
                    services.AddTransient(serviceType, handlerType);
                }
            }
        }
    }

    private static Type GetServiceType(Type messageType)
    {
        if (typeof(ICommand).IsAssignableFrom(messageType))
        {
            return typeof(ICommandHandler<>).MakeGenericType(messageType);
        }

        if (QueryTypes.TryGetResultType(messageType, out var resultType))
        {
            return typeof(IQueryHandler<,>).MakeGenericType(messageType, resultType);
        }

        return typeof(IEventHandler<>).MakeGenericType(messageType);
    }

    private static bool IsHandlerContract(Type messageType, Type handlerServiceType)
    {
        if (!handlerServiceType.IsGenericType)
        {
            return false;
        }

        var definition = handlerServiceType.GetGenericTypeDefinition();
        var arguments = handlerServiceType.GetGenericArguments();
        if (definition == typeof(ICommandHandler<>))
        {
            return typeof(ICommand).IsAssignableFrom(messageType) && arguments[0] == messageType;
        }

        if (definition == typeof(IEventHandler<>))
        {
            return typeof(IEvent).IsAssignableFrom(messageType) && arguments[0] == messageType;
        }

        return definition == typeof(IQueryHandler<,>)
            && QueryTypes.TryGetResultType(messageType, out var resultType)
            && arguments[0] == messageType
            && arguments[1] == resultType;
    }
}
