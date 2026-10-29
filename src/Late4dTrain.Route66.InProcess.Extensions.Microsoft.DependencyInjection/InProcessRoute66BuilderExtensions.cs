using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.InProcess;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InProcessRoute66BuilderExtensions
{
    public static void UseInProcess(this Route66Builder builder, Action<Route66InProcessOptions> configureOptions)
    {
        var inProcessOptions = new Route66InProcessOptions(builder.Services);
        configureOptions(inProcessOptions);

        foreach (var commandRoute in inProcessOptions.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
                new InProcessCommandTransport((message, cancellationToken) =>
                    InvokeSingleHandlerAsync(serviceProvider, commandRoute.HandlerServiceType, message, cancellationToken)));
        }

        foreach (var queryRoute in inProcessOptions.QueryRoutes)
        {
            builder.AddQueryRoute(queryRoute.QueryType, serviceProvider =>
                new InProcessQueryTransport((message, cancellationToken) =>
                    InvokeSingleHandlerAndGetResultAsync(serviceProvider, queryRoute.HandlerServiceType, message, cancellationToken)));
        }

        foreach (var eventRoute in inProcessOptions.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new InProcessEventTransport((message, cancellationToken) =>
                    InvokeManyHandlersAsync(serviceProvider, eventRoute.HandlerServiceTypes, message, cancellationToken)));
        }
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
