using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.InProcess;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InProcessRoute66OptionsExtensions
{
    public static void UseInProcess(this Route66Options options, Action<Route66InProcessOptions> configureOptions)
    {
        var context = options.Context as Route66OptionsContext;
        if (context is null)
            throw new InvalidOperationException("InProcess options context is required.");

        var inProcessOptions = new Route66InProcessOptions(context.Services);
        configureOptions(inProcessOptions);

        context.Services.AddSingleton<InProcessRouter>(serviceProvider =>
        {
            var router = new InProcessRouter();

            foreach (var commandRoute in inProcessOptions.CommandRoutes)
            {
                router.AddCommandRoute(
                    commandRoute.CommandType,
                    new InProcessCommandTransportFactory((message, cancellationToken) =>
                        InvokeSingleHandlerAsync(serviceProvider, commandRoute.HandlerServiceType, message, cancellationToken)));
            }

            foreach (var queryRoute in inProcessOptions.QueryRoutes)
            {
                router.AddQueryRoute(
                    queryRoute.QueryType,
                    new InProcessQueryTransportFactory((message, cancellationToken) =>
                        InvokeSingleHandlerAndGetResultAsync(serviceProvider, queryRoute.HandlerServiceType, message, cancellationToken)));
            }

            foreach (var eventRoute in inProcessOptions.EventRoutes)
            {
                router.AddEventRoute(
                    eventRoute.EventType,
                    new InProcessEventTransportFactory((message, cancellationToken) =>
                        InvokeManyHandlersAsync(serviceProvider, eventRoute.HandlerServiceTypes, message, cancellationToken)));
            }

            return router;
        });

        context.Services.AddSingleton<ICommandRouter>(serviceProvider => serviceProvider.GetRequiredService<InProcessRouter>());
        context.Services.AddSingleton<IEventRouter>(serviceProvider => serviceProvider.GetRequiredService<InProcessRouter>());
        context.Services.AddSingleton<IQueryRouter>(serviceProvider => serviceProvider.GetRequiredService<InProcessRouter>());
        context.Services.AddSingleton<IRouter>(serviceProvider => serviceProvider.GetRequiredService<InProcessRouter>());
    }

    private static async Task InvokeSingleHandlerAsync(IServiceProvider serviceProvider, Type handlerServiceType, object message, CancellationToken cancellationToken)
    {
        var handler = serviceProvider.GetRequiredService(handlerServiceType);
        var invocation = InvokeHandle(handlerServiceType, handler, message, cancellationToken);
        await AwaitTaskAsync(invocation);
    }

    private static async Task<object?> InvokeSingleHandlerAndGetResultAsync(IServiceProvider serviceProvider, Type handlerServiceType, object message, CancellationToken cancellationToken)
    {
        var handler = serviceProvider.GetRequiredService(handlerServiceType);
        var invocation = InvokeHandle(handlerServiceType, handler, message, cancellationToken);
        return await AwaitTaskResultAsync(invocation);
    }

    private static async Task InvokeManyHandlersAsync(IServiceProvider serviceProvider, IReadOnlyCollection<Type> handlerServiceTypes, object message, CancellationToken cancellationToken)
    {
        foreach (var handlerServiceType in handlerServiceTypes)
        {
            var handlers = serviceProvider.GetServices(handlerServiceType).ToList();
            foreach (var handler in handlers.Where(static h => h is not null).Select(static h => h!))
            {
                var invocation = InvokeHandle(handlerServiceType, handler, message, cancellationToken);
                await AwaitTaskAsync(invocation);
            }
        }
    }

    private static object InvokeHandle(Type handlerServiceType, object handler, object message, CancellationToken cancellationToken)
    {
        var handleMethod = handlerServiceType.GetMethod("HandleAsync")
                           ?? throw new InvalidOperationException($"No HandleAsync method found for {handlerServiceType.FullName}");

        return handleMethod.Invoke(handler, new[] { message, (object)cancellationToken })
               ?? throw new InvalidOperationException($"Handler invocation returned null for {handlerServiceType.FullName}");
    }

    private static async Task AwaitTaskAsync(object taskObject)
    {
        if (taskObject is not Task task)
        {
            throw new InvalidOperationException("Handler invocation did not return a Task instance.");
        }

        await task;
    }

    private static async Task<object?> AwaitTaskResultAsync(object taskObject)
    {
        if (taskObject is not Task task)
        {
            throw new InvalidOperationException("Handler invocation did not return a Task instance.");
        }

        await task;

        var taskType = task.GetType();
        if (!taskType.IsGenericType)
        {
            return null;
        }

        return taskType.GetProperty("Result")?.GetValue(task);
    }
}

public class Route66InProcessOptions
{
    private readonly IServiceCollection _services;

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

public class InProcessCommandRoute
{
    public InProcessCommandRoute(Type commandType, Type handlerServiceType)
    {
        CommandType = commandType;
        HandlerServiceType = handlerServiceType;
    }

    public Type CommandType { get; }
    public Type HandlerServiceType { get; }
}

public class InProcessQueryRoute
{
    public InProcessQueryRoute(Type queryType, Type handlerServiceType)
    {
        QueryType = queryType;
        HandlerServiceType = handlerServiceType;
    }

    public Type QueryType { get; }
    public Type HandlerServiceType { get; }
}

public class InProcessEventRoute
{
    public InProcessEventRoute(Type eventType, IReadOnlyCollection<Type> handlerServiceTypes)
    {
        EventType = eventType;
        HandlerServiceTypes = handlerServiceTypes;
    }

    public Type EventType { get; }
    public IReadOnlyCollection<Type> HandlerServiceTypes { get; }
}
