using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusCommandRoute
{
    public ServiceBusCommandRoute(Type commandType, string queueName)
    {
        CommandType = commandType;
        QueueName = queueName;
    }

    public Type CommandType { get; }
    public string QueueName { get; }
}
