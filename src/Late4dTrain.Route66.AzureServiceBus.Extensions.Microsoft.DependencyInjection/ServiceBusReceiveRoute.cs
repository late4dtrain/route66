using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusReceiveRoute
{
    public ServiceBusReceiveRoute(Type messageType, string queueOrTopicName, string? subscriptionName, bool requireHandler = false,
        string? recoveryEndpoint = null, bool importDeadLetters = false)
    {
        MessageType = messageType;
        RequireHandler = requireHandler;
        RecoveryEndpoint = recoveryEndpoint;
        ImportDeadLetters = importDeadLetters;
        QueueOrTopicName = queueOrTopicName;
        SubscriptionName = subscriptionName;
    }

    public Type MessageType { get; }
    public bool RequireHandler { get; }
    public string? RecoveryEndpoint { get; }
    public bool ImportDeadLetters { get; }
    public string QueueOrTopicName { get; }

    // Null when receiving from a queue.
    public string? SubscriptionName { get; }
}
