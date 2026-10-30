using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class RabbitMqRoute66BuilderExtensions
{
    // Returns a builder for what else to do with the broker, such as EnsureCreated().
    public static Route66RabbitMqBuilder UseRabbitMq(this Route66Builder builder, string connectionString, Action<Route66RabbitMqOptions> configureOptions)
    {
        var options = new Route66RabbitMqOptions
        {
            ConnectionString = connectionString
        };

        configureOptions(options);

        var serializer = options.Serializer;
        builder.Services.TryAddSingleton<RabbitMqConnectionCache>();

        foreach (var commandRoute in options.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
                new RabbitMqCommandTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(options.ConnectionString),
                    commandRoute.QueueName,
                    serviceProvider.GetEnvelopeFactoryFor(commandRoute.CommandType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqCommandTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new RabbitMqEventTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(options.ConnectionString),
                    eventRoute.ExchangeName,
                    eventRoute.RoutingKey,
                    serviceProvider.GetEnvelopeFactoryFor(eventRoute.EventType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqEventTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        AddReceiveLoops(builder, options);

        return new Route66RabbitMqBuilder(builder.Services, options);
    }

    // One receive loop per queue, started and stopped with the host.
    private static void AddReceiveLoops(Route66Builder builder, Route66RabbitMqOptions options)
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
        foreach (var queue in options.ReceiveRoutes.GroupBy(route => route.QueueName))
        {
            var messageTypes = queue.Select(route => route.MessageType).Distinct().ToList();
            builder.Services.AddSingleton(serviceProvider => new RabbitMqReceiveLoop(
                serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetReceivingConnection(options.ConnectionString),
                queue.Key,
                maxConcurrentMessages,
                new ReceivedMessageProcessor(
                    serviceProvider.GetMessageTypesByName(messageTypes),
                    serializer,
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetService<IHandledMessageStore>(),
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ReceivedMessageProcessor>(),
                    serviceProvider.GetRequiredService<Route66Metrics>()),
                serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqReceiveLoop>() ?? NullLogger<RabbitMqReceiveLoop>.Instance,
                serviceProvider.GetRequiredService<Route66Metrics>()));
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RabbitMqReceiveHostedService>());
    }
}
