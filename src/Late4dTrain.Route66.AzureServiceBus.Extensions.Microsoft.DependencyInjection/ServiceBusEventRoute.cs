using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusEventRoute
{
    public ServiceBusEventRoute(Type eventType, string topicName, bool useSessions = false)
    {
        if (useSessions && string.IsNullOrWhiteSpace(topicName))
            throw new InvalidOperationException("A session publisher needs a destination topic.");

        EventType = eventType;
        TopicName = topicName;
        UseSessions = useSessions;
    }

    public bool UseSessions { get; }
    public Type EventType { get; }
    public string TopicName { get; }
}
