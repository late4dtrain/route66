using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Factories;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;

namespace Late4dTrain.Route66.InProcess;

public class InProcessCommandTransport : ICommandTransport
{
    private readonly Func<object, CancellationToken, Task> _invoke;

    public InProcessCommandTransport(Func<object, CancellationToken, Task> invoke)
    {
        _invoke = invoke;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        await _invoke(message!, cancellationToken);
    }
}

public class InProcessQueryTransport : IQueryTransport
{
    private readonly Func<object, CancellationToken, Task<object?>> _invoke;

    public InProcessQueryTransport(Func<object, CancellationToken, Task<object?>> invoke)
    {
        _invoke = invoke;
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var result = await _invoke(message!, cancellationToken);

        if (result is TResult typedResult)
        {
            return typedResult;
        }

        throw new InvalidOperationException($"Query invocation did not return {typeof(TResult).FullName}.");
    }
}

public class InProcessEventTransport : IEventTransport
{
    private readonly Func<object, CancellationToken, Task> _invokeAll;

    public InProcessEventTransport(Func<object, CancellationToken, Task> invokeAll)
    {
        _invokeAll = invokeAll;
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        await _invokeAll(message!, cancellationToken);
    }
}

public class InProcessCommandTransportFactory : ICommandTransportFactory
{
    private readonly Func<object, CancellationToken, Task> _invoke;

    public InProcessCommandTransportFactory(Func<object, CancellationToken, Task> invoke)
    {
        _invoke = invoke;
    }

    public ICommandTransport Create()
    {
        return new InProcessCommandTransport(_invoke);
    }
}

public class InProcessQueryTransportFactory : IQueryTransportFactory
{
    private readonly Func<object, CancellationToken, Task<object?>> _invoke;

    public InProcessQueryTransportFactory(Func<object, CancellationToken, Task<object?>> invoke)
    {
        _invoke = invoke;
    }

    public IQueryTransport Create()
    {
        return new InProcessQueryTransport(_invoke);
    }
}

public class InProcessEventTransportFactory : IEventTransportFactory
{
    private readonly Func<object, CancellationToken, Task> _invokeAll;

    public InProcessEventTransportFactory(Func<object, CancellationToken, Task> invokeAll)
    {
        _invokeAll = invokeAll;
    }

    public IEventTransport Create()
    {
        return new InProcessEventTransport(_invokeAll);
    }
}

public class InProcessRouter : IRouter
{
    private IDictionary<Type, ICommandTransportFactory> CommandRoutes { get; } = new Dictionary<Type, ICommandTransportFactory>();
    private IDictionary<Type, IEventTransportFactory> EventRoutes { get; } = new Dictionary<Type, IEventTransportFactory>();
    private IDictionary<Type, IQueryTransportFactory> QueryRoutes { get; } = new Dictionary<Type, IQueryTransportFactory>();

    public void AddCommandRoute(Type commandType, ICommandTransportFactory transportFactory)
    {
        CommandRoutes[commandType] = transportFactory;
    }

    public void AddEventRoute(Type eventType, IEventTransportFactory transportFactory)
    {
        EventRoutes[eventType] = transportFactory;
    }

    public void AddQueryRoute(Type queryType, IQueryTransportFactory transportFactory)
    {
        QueryRoutes[queryType] = transportFactory;
    }

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var commandType = typeof(TCommand);
        if (CommandRoutes.TryGetValue(commandType, out var transportFactory))
        {
            var transport = transportFactory.Create();
            await transport.SendAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for command type {commandType.FullName}");
        }
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var eventType = typeof(TEvent);
        if (EventRoutes.TryGetValue(eventType, out var transportFactory))
        {
            var transport = transportFactory.Create();
            await transport.PublishAsync(message, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"No route found for event type {eventType.FullName}");
        }
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var queryType = typeof(TQuery);
        if (QueryRoutes.TryGetValue(queryType, out var transportFactory))
        {
            var transport = transportFactory.Create();
            return await transport.QueryAsync<TQuery, TResult>(message, cancellationToken);
        }

        throw new InvalidOperationException($"No route found for query type {queryType.FullName}");
    }
}
