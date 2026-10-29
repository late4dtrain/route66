using System;
using Late4dTrain.Route66.InProcess;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InProcessRoute66BuilderExtensions
{
    public static void UseInProcess(this Route66Builder builder, Action<Route66InProcessOptions> configureOptions)
    {
        var inProcessOptions = new Route66InProcessOptions(builder.Services);
        configureOptions(inProcessOptions);

        foreach (var commandType in inProcessOptions.CommandTypes)
        {
            builder.AddCommandRoute(commandType, serviceProvider =>
                new InProcessCommandTransport(serviceProvider.GetRequiredService<IServiceScopeFactory>()));
        }

        foreach (var queryType in inProcessOptions.QueryTypes)
        {
            builder.AddQueryRoute(queryType, serviceProvider =>
                new InProcessQueryTransport(serviceProvider.GetRequiredService<IServiceScopeFactory>()));
        }

        foreach (var eventType in inProcessOptions.EventTypes)
        {
            builder.AddEventRoute(eventType, serviceProvider =>
                new InProcessEventTransport(serviceProvider.GetRequiredService<IServiceScopeFactory>()));
        }
    }
}
