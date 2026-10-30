using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ServiceBusRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseAzureServiceBus reads when it isn't given a connection string.
    public const string ConfigurationSection = "AzureServiceBus";

    // Returns a builder for what else to do with the namespace, such as EnsureCreated().
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        var options = new Route66AzureServiceBusOptions
        {
            ConnectionString = connectionString
        };

        configureOptions(options);
        AddRoutes(builder, options);

        return new Route66AzureServiceBusBuilder(builder.Services, options);
    }

    // Reads the connection string, settings and routes from the AzureServiceBus section of the configuration given to
    // AddRoute66, e.g. Route66:AzureServiceBus. configureOptions can add to them in code.
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, Action<Route66AzureServiceBusOptions>? configureOptions = null)
    {
        var section = builder.Configuration?.GetSection(ConfigurationSection) ?? throw new InvalidOperationException(
            "UseAzureServiceBus without a connection string reads its settings from configuration, but AddRoute66 wasn't given any. " +
            "Call AddRoute66(configuration.GetSection(\"Route66\"), …), or pass UseAzureServiceBus a connection string.");

        return builder.UseAzureServiceBus(section, configureOptions);
    }

    // The same, from any section: for a second namespace, say. The section holds:
    // - ConnectionString (required), MaxConcurrentMessages and EnsureCreated;
    // - Send: entries of MessageType and Queue;
    // - Publish: entries of MessageType and Topic;
    // - Receive: entries of MessageType, and Queue, or Topic and Subscription.
    // MessageType is the message's CloudEvents type name; see Route66Builder.GetMessageType.
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, IConfiguration section, Action<Route66AzureServiceBusOptions>? configureOptions = null)
    {
        section.EnsureOnlyKnownSettings("ConnectionString", "MaxConcurrentMessages", "EnsureCreated", "Send", "Publish", "Receive");
        var options = new Route66AzureServiceBusOptions
        {
            ConnectionString = section.GetRequiredSetting("ConnectionString")
        };

        if (section.GetValue<int?>("MaxConcurrentMessages") is { } maxConcurrentMessages)
        {
            options.MaxConcurrentMessages = maxConcurrentMessages;
        }

        configureOptions?.Invoke(options);

        // Routes name message types by their CloudEvents type, which only settles once AddRoute66's callback has finished.
        builder.WhenConfigured(() =>
        {
            AddConfiguredRoutes(builder, section, options);
            AddRoutes(builder, options);
        });

        var serviceBus = new Route66AzureServiceBusBuilder(builder.Services, options);
        if (section.GetValue<bool>("EnsureCreated"))
        {
            serviceBus.EnsureCreated();
        }

        return serviceBus;
    }

    private static void AddConfiguredRoutes(Route66Builder builder, IConfiguration section, Route66AzureServiceBusOptions options)
    {
        foreach (var route in section.GetEntries("Send"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue");
            var commandType = GetMessageType(builder, route, typeof(ICommand), "a command");
            options.CommandRoutes.Add(new ServiceBusCommandRoute(commandType, route.GetRequiredSetting("Queue")));
        }

        foreach (var route in section.GetEntries("Publish"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Topic");
            var eventType = GetMessageType(builder, route, typeof(IEvent), "an event");
            options.EventRoutes.Add(new ServiceBusEventRoute(eventType, route.GetRequiredSetting("Topic")));
        }

        foreach (var route in section.GetEntries("Receive"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue", "Topic", "Subscription");
            var messageType = GetMessageType(builder, route, typeof(IMessage), "a command or an event");
            if (!typeof(ICommand).IsAssignableFrom(messageType) && !typeof(IEvent).IsAssignableFrom(messageType))
            {
                throw new InvalidOperationException($"{route.PathOf("MessageType")} names {messageType.FullName}, which isn't a command or an event, so it can't be received.");
            }

            options.ReceiveRoutes.Add(route["Queue"] is { Length: > 0 } queueName && route["Topic"] is null
                ? new ServiceBusReceiveRoute(messageType, queueName, null)
                : new ServiceBusReceiveRoute(messageType, route.GetRequiredSetting("Topic"), route.GetRequiredSetting("Subscription")));
        }
    }

    private static Type GetMessageType(Route66Builder builder, IConfigurationSection route, Type requiredKind, string kindName)
    {
        var messageType = builder.GetMessageType(route.GetRequiredSetting("MessageType"), route.PathOf("MessageType"));
        if (!requiredKind.IsAssignableFrom(messageType))
        {
            throw new InvalidOperationException($"{route.PathOf("MessageType")} names {messageType.FullName}, which isn't {kindName}.");
        }

        return messageType;
    }

    private static void AddRoutes(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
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
