using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusQueryRoute
{
    public ServiceBusQueryRoute(Type queryType, string queueName)
    {
        QueryType = queryType;
        QueueName = queueName;
    }

    public Type QueryType { get; }
    public string QueueName { get; }
}
