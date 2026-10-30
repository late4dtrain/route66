using System.Collections.Generic;

namespace Late4dTrain.Route66.RabbitMq;

// RabbitMQ's names in the OpenTelemetry semantic conventions for messaging.
internal static class RabbitMqTelemetry
{
    public const string MessagingSystem = "rabbitmq";
    public const string RoutingKeyTag = "messaging.rabbitmq.destination.routing_key";
    public const string DeliveryTagTag = "messaging.rabbitmq.message.delivery_tag";

    private const string DefaultExchange = "amq.default";

    // "{exchange}:{routing key}", leaving out an empty part; a command, through the default exchange, is just its queue.
    public static string PublishDestination(string exchangeName, string routingKey)
    {
        var name = Join(exchangeName, routingKey, null);

        return name.Length == 0 ? DefaultExchange : name;
    }

    // "{exchange}:{routing key}:{queue}", leaving out empty parts, and the queue when the routing key is its name.
    public static string ProcessDestination(string exchangeName, string routingKey, string queueName)
    {
        return Join(exchangeName, routingKey, routingKey == queueName ? null : queueName);
    }

    private static string Join(string exchangeName, string routingKey, string? queueName)
    {
        var parts = new List<string>(3);
        foreach (var part in new[] { exchangeName, routingKey, queueName })
        {
            if (!string.IsNullOrEmpty(part))
            {
                parts.Add(part!);
            }
        }

        return string.Join(":", parts);
    }
}
