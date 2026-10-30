using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ServiceBusRoute66BuilderExtensions
{
    // Returns a builder for what else to do with the namespace, such as EnsureCreated().
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        var options = new Route66AzureServiceBusOptions
        {
            ConnectionString = connectionString
        };

        configureOptions(options);

        var serializer = options.Serializer;
        builder.Services.TryAddSingleton<ServiceBusClientCache>();
        builder.Services.TryAddSingleton<ServiceBusAdministrationClientFactory>();

        foreach (var commandRoute in options.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
                new ServiceBusCommandTransport(
                    serviceProvider.GetRequiredService<ServiceBusClientCache>()
                        .CreateSender(options.ConnectionString, commandRoute.QueueName, commandRoute.CommandType.Name),
                    serviceProvider.GetEnvelopeFactoryFor(commandRoute.CommandType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusCommandTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new ServiceBusEventTransport(
                    serviceProvider.GetRequiredService<ServiceBusClientCache>()
                        .CreateSender(options.ConnectionString, eventRoute.TopicName, eventRoute.EventType.Name),
                    serviceProvider.GetEnvelopeFactoryFor(eventRoute.EventType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusEventTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        AddReceiveLoops(builder, options);

        return new Route66AzureServiceBusBuilder(builder.Services, options);
    }

    // One receive loop per queue or subscription, started and stopped with the host.
    private static void AddReceiveLoops(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
        if (options.ReceiveRoutes.Count == 0)
        {
            return;
        }

        foreach (var commandType in options.ReceiveRoutes.Select(route => route.MessageType).Where(typeof(ICommand).IsAssignableFrom).Distinct())
        {
            builder.AddRegistrationCheck(() => HandlerRegistrationChecks.EnsureExactlyOneCommandHandler(builder.Services, commandType));
        }

        var serializer = options.Serializer;
        var maxConcurrentMessages = options.MaxConcurrentMessages;
        foreach (var entity in options.ReceiveRoutes.GroupBy(route => (route.QueueOrTopicName, route.SubscriptionName)))
        {
            var messageTypes = entity.Select(route => route.MessageType).Distinct().ToList();
            builder.Services.AddSingleton(serviceProvider => new ServiceBusReceiveLoop(
                serviceProvider.GetRequiredService<ServiceBusClientCache>()
                    .CreateProcessor(options.ConnectionString, entity.Key.QueueOrTopicName, entity.Key.SubscriptionName, maxConcurrentMessages),
                new ReceivedMessageProcessor(
                    serviceProvider.GetMessageTypesByName(messageTypes),
                    serializer,
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetService<IHandledMessageStore>(),
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ReceivedMessageProcessor>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()),
                serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusReceiveLoop>() ?? NullLogger<ServiceBusReceiveLoop>.Instance,
                serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ServiceBusReceiveHostedService>());
    }
}
