using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusEventRoute
{
    public ServiceBusEventRoute(Type eventType, string topicName)
    {
        EventType = eventType;
        TopicName = topicName;
    }

    public Type EventType { get; }
    public string TopicName { get; }
}
