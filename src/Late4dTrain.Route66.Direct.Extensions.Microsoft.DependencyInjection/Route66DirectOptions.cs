using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66DirectOptions
{
    private readonly HashSet<Type> _registeredMessageTypes = new();
    private readonly HashSet<Type> _registeredCommandTypes = new();
    private readonly HashSet<Type> _registeredQueryTypes = new();
    private readonly HashSet<Type> _registeredEventTypes = new();

    internal List<Route66HandlerRegistration> HandlerRegistrations { get; } = new();

    internal List<Type> CommandTypes { get; } = new();
    internal List<(Type QueryType, Type ResultType)> Queries { get; } = new();
    internal List<Type> EventTypes { get; } = new();

    // Selects every supported local route implemented by the message type and can register its inferred handler contract.
    public DirectReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        var messageType = typeof(TMessage);
        var registration = new Route66HandlerRegistration(messageType);
        HandlerRegistrations.Add(registration);
        AddDirectRoute(messageType);
        return new DirectReceiveRouteBuilder(registration);
    }

    public void Send<TCommand>() where TCommand : ICommand
    {
        AddCommandRoute(typeof(TCommand));
    }

    // Makes scheduled use explicit; scheduled and immediate sends share the same command route.
    public void ScheduleSend<TCommand>() where TCommand : ICommand
    {
        AddCommandRoute(typeof(TCommand));
    }

    public void Publish<TEvent>() where TEvent : IEvent
    {
        AddEventRoute(typeof(TEvent));
    }

    // Makes scheduled use explicit; scheduled and immediate publishes share the same event route.
    public void SchedulePublish<TEvent>() where TEvent : IEvent
    {
        AddEventRoute(typeof(TEvent));
    }

    public void Query<TQuery>() where TQuery : IMessage
    {
        var messageType = typeof(TQuery);
        var resultType = QueryTypes.GetResultType(messageType, $"Query<{messageType.Name}>()");
        AddQueryRoute(messageType, resultType);
    }

    internal void AddDirectRoute(Type messageType)
    {
        if (!_registeredMessageTypes.Add(messageType))
        {
            return;
        }

        if (typeof(ICommand).IsAssignableFrom(messageType))
        {
            AddCommandRoute(messageType);
        }

        if (QueryTypes.TryGetResultType(messageType, out var queryResultType))
        {
            AddQueryRoute(messageType, queryResultType);
        }

        // Event handlers are resolved when the event is published, so any number (including none) is fine.
        if (typeof(IEvent).IsAssignableFrom(messageType))
        {
            AddEventRoute(messageType);
        }
    }

    private void AddCommandRoute(Type messageType)
    {
        if (_registeredCommandTypes.Add(messageType))
        {
            CommandTypes.Add(messageType);
        }
    }

    private void AddQueryRoute(Type messageType, Type resultType)
    {
        if (_registeredQueryTypes.Add(messageType))
        {
            Queries.Add((messageType, resultType));
        }
    }

    private void AddEventRoute(Type messageType)
    {
        if (_registeredEventTypes.Add(messageType))
        {
            EventTypes.Add(messageType);
        }
    }
}
