using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66InProcessOptions
{
    private static readonly Type[] HandlerInterfaces =
    {
        typeof(ICommandHandler<>),
        typeof(IQueryHandler<,>),
        typeof(IEventHandler<>)
    };

    private readonly HashSet<Type> _registeredMessageTypes = new();

    internal List<Route66HandlerRegistration> HandlerRegistrations { get; } = new();

    internal List<Type> CommandTypes { get; } = new();
    internal List<(Type QueryType, Type ResultType)> Queries { get; } = new();
    internal List<Type> EventTypes { get; } = new();

    // Selects local dispatch and optionally registers its handler implementations as transient.
    public InProcessReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        var registration = new Route66HandlerRegistration(typeof(TMessage));
        HandlerRegistrations.Add(registration);
        return new InProcessReceiveRouteBuilder(this, registration);
    }

    public void RegisterHandlersFor<TMessage>()
    {
        RegisterHandlersFor(typeof(TMessage));
    }

    // Routes the messages handled by the assembly's handler classes. Messages without a handler there
    // (for example commands handled by another service over a broker) are left for other transports.
    public void RegisterHandlersFromAssembly(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
            {
                continue;
            }

            foreach (var messageType in GetHandledMessageTypes(type))
            {
                RegisterHandlersFor(messageType);
            }
        }
    }

    internal void RegisterHandlersFor(Type messageType)
    {
        if (!_registeredMessageTypes.Add(messageType))
        {
            return;
        }

        if (typeof(ICommand).IsAssignableFrom(messageType))
        {
            CommandTypes.Add(messageType);
        }

        if (IsQueryType(messageType, out var queryResultType) && queryResultType is not null)
        {
            Queries.Add((messageType, queryResultType));
        }

        // Event handlers are resolved when the event is published, so any number (including none) is fine.
        if (typeof(IEvent).IsAssignableFrom(messageType))
        {
            EventTypes.Add(messageType);
        }
    }

    private static IEnumerable<Type> GetHandledMessageTypes(Type handlerType)
    {
        return handlerType.GetInterfaces()
            .Where(interfaceType =>
                interfaceType.IsGenericType &&
                HandlerInterfaces.Contains(interfaceType.GetGenericTypeDefinition()))
            .Select(interfaceType => interfaceType.GetGenericArguments()[0]);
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
