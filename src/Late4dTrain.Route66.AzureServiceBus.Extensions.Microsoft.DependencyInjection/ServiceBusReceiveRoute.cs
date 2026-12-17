using System;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusReceiveRoute
{
    public ServiceBusReceiveRoute(Type messageType, string queueOrTopicName, string? subscriptionName, bool requireHandler = false,
        string? recoveryEndpoint = null, bool importDeadLetters = false, string? endpointName = null, bool useSessions = false)
    {
        if (endpointName is not null || useSessions)
        {
            if (string.IsNullOrWhiteSpace(queueOrTopicName) || subscriptionName is not null && string.IsNullOrWhiteSpace(subscriptionName))
                throw new InvalidOperationException("A named or session receiver needs a source queue or subscription.");
            if (queueOrTopicName.Contains("/Subscriptions/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Specify Topic and Subscription separately for a named or session receiver. Call From(topicName, subscriptionName).");
        }

        MessageType = messageType;
        RequireHandler = requireHandler;
        EndpointName = endpointName;
        UseSessions = useSessions;
        RecoveryEndpoint = recoveryEndpoint;
        ImportDeadLetters = importDeadLetters;
        QueueOrTopicName = queueOrTopicName;
        SubscriptionName = subscriptionName;
    }

    public Type MessageType { get; }
    public bool RequireHandler { get; }
    public string? EndpointName { get; }
    public bool UseSessions { get; }
    public string? RecoveryEndpoint { get; }
    public bool ImportDeadLetters { get; }
    public string QueueOrTopicName { get; }

    // Null when receiving from a queue.
    public string? SubscriptionName { get; }
}
