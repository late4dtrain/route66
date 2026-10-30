using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66RabbitMqOptions _options;

    public RabbitMqReceiveRouteBuilder(Type messageType, Route66RabbitMqOptions options)
    {
        _messageType = messageType;
        _options = options;
    }

    // For events, the queue that this application has bound to the exchange they are published to.
    public RabbitMqReceiveQueueBuilder From(string queueName)
    {
        var route = new RabbitMqReceiveRoute(_messageType, queueName);
        _options.ReceiveRoutes.Add(route);

        return new RabbitMqReceiveQueueBuilder(route);
    }
}
