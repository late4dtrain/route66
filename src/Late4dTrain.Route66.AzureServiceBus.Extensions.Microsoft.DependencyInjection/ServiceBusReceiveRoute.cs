using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusReceiveRoute
{
    public ServiceBusReceiveRoute(Type messageType, string queueOrTopicName, string? subscriptionName)
    {
        MessageType = messageType;
        QueueOrTopicName = queueOrTopicName;
        SubscriptionName = subscriptionName;
    }

    public Type MessageType { get; }
    public string QueueOrTopicName { get; }

    // Null when receiving from a queue.
    public string? SubscriptionName { get; }
}
