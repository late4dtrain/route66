using System;
using System.Collections.Generic;

namespace Late4dTrain.Route66.DependencyInjection;

internal class RabbitMqReceiveRoute
{
    public RabbitMqReceiveRoute(Type messageType, string queueName)
    {
        MessageType = messageType;
        QueueName = queueName;
    }

    public Type MessageType { get; }
    public string QueueName { get; }

    // The exchanges EnsureCreated() binds the queue to, from BoundTo.
    public List<RabbitMqBinding> Bindings { get; } = new();
}
