using System;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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

        var serializer = options.Serializer;
        builder.Services.TryAddSingleton<ServiceBusClientCache>();

        foreach (var commandRoute in options.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
                new ServiceBusCommandTransport(
                    serviceProvider.GetRequiredService<ServiceBusClientCache>()
                        .CreateSender(options.ConnectionString, commandRoute.QueueName, commandRoute.CommandType.Name),
                    serviceProvider.GetRequiredService<MessageEnvelopeFactory>(),
                    serializer));
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new ServiceBusEventTransport(
                    serviceProvider.GetRequiredService<ServiceBusClientCache>()
                        .CreateSender(options.ConnectionString, eventRoute.TopicName, eventRoute.EventType.Name),
                    serviceProvider.GetRequiredService<MessageEnvelopeFactory>(),
                    serializer));
        }
    }
}
