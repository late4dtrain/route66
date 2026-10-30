using System;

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
}
