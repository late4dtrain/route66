using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66InProcessOptions
{
    private readonly IServiceCollection _services;
    private readonly HashSet<Type> _registeredMessageTypes = new();

    public Route66InProcessOptions(IServiceCollection services)
    {
        _services = services;
    }

    internal List<InProcessCommandRoute> CommandRoutes { get; } = new();
    internal List<InProcessQueryRoute> QueryRoutes { get; } = new();
    internal List<InProcessEventRoute> EventRoutes { get; } = new();

    public void RegisterHandlersFor<TMessage>()
    {
        RegisterHandlersFor(typeof(TMessage));
    }

    public void RegisterHandlersFromAssembly(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract)
            {
                continue;
            }

            if (typeof(ICommand).IsAssignableFrom(type) ||
                typeof(IEvent).IsAssignableFrom(type) ||
                IsQueryType(type, out _))
            {
                RegisterHandlersFor(type);
            }
        }
    }

    private void RegisterHandlersFor(Type messageType)
    {
        if (!_registeredMessageTypes.Add(messageType))
        {
            return;
        }

        if (typeof(ICommand).IsAssignableFrom(messageType))
        {
            var commandHandlerServiceType = FindCommandHandlerServiceType(messageType);
            CommandRoutes.Add(new InProcessCommandRoute(messageType, commandHandlerServiceType));
        }

        if (IsQueryType(messageType, out var queryResultType) && queryResultType is not null)
        {
            var queryHandlerServiceType = FindQueryHandlerServiceType(messageType, queryResultType);
            QueryRoutes.Add(new InProcessQueryRoute(messageType, queryHandlerServiceType));
        }

        if (typeof(IEvent).IsAssignableFrom(messageType))
        {
            var eventHandlerServiceType = typeof(IEventHandler<>).MakeGenericType(messageType);
            var handlers = _services
                .Where(serviceDescriptor => serviceDescriptor.ServiceType == eventHandlerServiceType)
                .Select(serviceDescriptor => serviceDescriptor.ServiceType)
                .Distinct()
                .ToList();

            EventRoutes.Add(new InProcessEventRoute(messageType, handlers));
        }
    }

    private Type FindCommandHandlerServiceType(Type commandType)
    {
        var registrations = _services
            .Where(serviceDescriptor =>
                serviceDescriptor.ServiceType.IsGenericType &&
                serviceDescriptor.ServiceType.GetGenericTypeDefinition() == typeof(ICommandHandler<,>) &&
                serviceDescriptor.ServiceType.GetGenericArguments()[0] == commandType)
            .ToList();

        if (registrations.Count == 0)
        {
            throw new InvalidOperationException($"No command handler registered for command type {commandType.FullName}");
        }

        if (registrations.Count > 1)
        {
            throw new InvalidOperationException($"Multiple command handlers registered for command type {commandType.FullName}. Exactly one handler is required.");
        }

        return registrations[0].ServiceType;
    }

    private Type FindQueryHandlerServiceType(Type queryType, Type queryResultType)
    {
        var queryHandlerServiceType = typeof(IQueryHandler<,>).MakeGenericType(queryType, queryResultType);
        var registrations = _services
            .Where(serviceDescriptor => serviceDescriptor.ServiceType == queryHandlerServiceType)
            .ToList();

        if (registrations.Count == 0)
        {
            throw new InvalidOperationException($"No query handler registered for query type {queryType.FullName}");
        }

        if (registrations.Count > 1)
        {
            throw new InvalidOperationException($"Multiple query handlers registered for query type {queryType.FullName}. Exactly one handler is required.");
        }

        return queryHandlerServiceType;
    }

    private static bool IsQueryType(Type type, out Type? resultType)
    {
        var queryInterface = type.GetInterfaces()
            .FirstOrDefault(interfaceType =>
                interfaceType.IsGenericType &&
                interfaceType.GetGenericTypeDefinition() == typeof(IQuery<>));

        resultType = queryInterface?.GetGenericArguments()[0];
        return queryInterface is not null;
    }
}
