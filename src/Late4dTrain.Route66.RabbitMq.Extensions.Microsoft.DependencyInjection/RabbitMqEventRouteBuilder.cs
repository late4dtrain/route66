using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqEventRouteBuilder
{
    private readonly Type _eventType;
    private readonly Route66RabbitMqOptions _options;
    private bool _requireRoute;

    public RabbitMqEventRouteBuilder(Type eventType, Route66RabbitMqOptions options)
    {
        _eventType = eventType;
        _options = options;
    }

    /// <summary>Use mandatory publishing. RabbitMQ returns the event if it cannot route it to any queue.</summary>
    public RabbitMqEventRouteBuilder RequireRoute()
    {
        _requireRoute = true;
        return this;
    }

    // Fanout exchanges ignore the routing key; direct and topic exchanges route on it.
    public void To(string exchangeName, string routingKey = "")
    {
        _options.EventRoutes.Add(new RabbitMqEventRoute(_eventType, exchangeName, routingKey, _requireRoute));
    }
}
