using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

// Shared by receive builders: a handler is registered only when its receive source is selected.
public sealed class Route66HandlerRegistration
{
    private readonly List<Type> _handlers = new();
    private bool _completed;

    public Route66HandlerRegistration(Type messageType)
    {
        ReceivableMessages.EnsureReceivable(messageType);
        MessageType = messageType;
    }

    public Type MessageType { get; }

    public void WithHandler<THandler>() where THandler : class
    {
        if (_completed)
        {
            throw new InvalidOperationException($"Receive<{MessageType.Name}>() has already selected its source.");
        }

        var handlerType = typeof(THandler);
        var serviceType = GetServiceType(MessageType);
        if (handlerType.IsAbstract || handlerType.ContainsGenericParameters || !serviceType.IsAssignableFrom(handlerType))
        {
            throw new InvalidOperationException($"{handlerType.FullName} must be a concrete, closed implementation of {serviceType} to handle {MessageType.FullName}.");
        }

        _handlers.Add(handlerType);
    }

    public void Complete() => _completed = true;

    public static void RegisterAll(IServiceCollection services, IEnumerable<Route66HandlerRegistration> registrations)
    {
        var completed = registrations.ToList();
        foreach (var registration in completed)
        {
            if (!registration._completed && registration._handlers.Count > 0)
            {
                throw new InvalidOperationException($"Receive<{registration.MessageType.Name}>().WithHandler(...) needs a source: call From(...) or FromDependencyInjection().");
            }
        }

        foreach (var registration in completed.Where(registration => registration._completed))
        {
            var serviceType = GetServiceType(registration.MessageType);
            foreach (var handlerType in registration._handlers)
            {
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
}
