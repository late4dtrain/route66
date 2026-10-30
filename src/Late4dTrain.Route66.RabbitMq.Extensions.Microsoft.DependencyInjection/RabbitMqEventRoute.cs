using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class RabbitMqEventRoute
{
    public RabbitMqEventRoute(Type eventType, string exchangeName, string routingKey)
    {
        EventType = eventType;
        ExchangeName = exchangeName;
        RoutingKey = routingKey;
    }

    public Type EventType { get; }
    public string ExchangeName { get; }
    public string RoutingKey { get; }
}
