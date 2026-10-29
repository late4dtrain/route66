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

    internal List<Type> CommandTypes { get; } = new();
    internal List<Type> QueryTypes { get; } = new();
    internal List<Type> EventTypes { get; } = new();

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
            EnsureExactlyOneHandler(typeof(ICommandHandler<>).MakeGenericType(messageType), "command", messageType);
            CommandTypes.Add(messageType);
        }

        if (IsQueryType(messageType, out var queryResultType) && queryResultType is not null)
        {
            EnsureExactlyOneHandler(typeof(IQueryHandler<,>).MakeGenericType(messageType, queryResultType), "query", messageType);
            QueryTypes.Add(messageType);
        }

        // Event handlers are resolved when the event is published, so any number (including none) is fine.
        if (typeof(IEvent).IsAssignableFrom(messageType))
        {
            EventTypes.Add(messageType);
        }
    }

    private void EnsureExactlyOneHandler(Type handlerServiceType, string messageKind, Type messageType)
    {
        var registrations = _services.Count(serviceDescriptor => serviceDescriptor.ServiceType == handlerServiceType);

        if (registrations == 0)
        {
            throw new InvalidOperationException($"No {messageKind} handler registered for {messageKind} type {messageType.FullName}");
        }

        if (registrations > 1)
        {
            throw new InvalidOperationException($"Multiple {messageKind} handlers registered for {messageKind} type {messageType.FullName}. Exactly one handler is required.");
        }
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
