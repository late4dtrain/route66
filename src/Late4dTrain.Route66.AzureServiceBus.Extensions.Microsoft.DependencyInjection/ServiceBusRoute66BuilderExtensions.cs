using System;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ServiceBusRoute66BuilderExtensions
{
    public static void UseAzureServiceBus(this Route66Builder builder, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        var options = new Route66AzureServiceBusOptions
        {
            ConnectionString = connectionString
        };

        configureOptions(options);
        var router = new ServiceBusRouter();

        // Configure command routes
        foreach (var commandRoute in options.CommandRoutes)
        {
            router.AddCommandRoute(commandRoute.CommandType, commandRoute.TransportFactory);
        }

        // Configure event routes
        foreach (var eventRoute in options.EventRoutes)
        {
            router.AddEventRoute(eventRoute.EventType, eventRoute.TransportFactory);
        }

        // Register the router with the services
        builder.Services.AddSingleton<ICommandRouter>(router);
        builder.Services.AddSingleton<IEventRouter>(router);
        builder.Services.AddSingleton<IBrokeredRouter>(router);
    }
}
