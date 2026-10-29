using System;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class RabbitMqRoute66BuilderExtensions
{
    public static void UseRabbitMq(this Route66Builder builder, string connectionString, Action<Route66RabbitMqOptions> configureOptions)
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
                    serviceProvider.GetRequiredService<MessageEnvelopeFactory>(),
                    serializer));
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new RabbitMqEventTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(options.ConnectionString),
                    eventRoute.ExchangeName,
                    eventRoute.RoutingKey,
                    serviceProvider.GetRequiredService<MessageEnvelopeFactory>(),
                    serializer));
        }
    }
}
