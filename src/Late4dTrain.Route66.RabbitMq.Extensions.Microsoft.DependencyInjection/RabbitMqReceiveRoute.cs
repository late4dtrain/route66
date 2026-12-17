using System;
using System.Collections.Generic;

namespace Late4dTrain.Route66.DependencyInjection;

internal class RabbitMqReceiveRoute
{
    public RabbitMqReceiveRoute(Type messageType, string queueName, bool requireHandler = false,
        string? recoveryEndpoint = null, string? deadLetterQueue = null, string? endpointName = null)
    {
        MessageType = messageType;
        RequireHandler = requireHandler;
        EndpointName = endpointName;
        RecoveryEndpoint = recoveryEndpoint;
        DeadLetterQueue = deadLetterQueue;
        QueueName = queueName;
    }

    public Type MessageType { get; }
    public bool RequireHandler { get; }
    public string? EndpointName { get; }
    public string? RecoveryEndpoint { get; }
    public string? DeadLetterQueue { get; }
    public string QueueName { get; }

    // The exchanges EnsureCreated() binds the queue to, from BoundTo.
    public List<RabbitMqBinding> Bindings { get; } = new();
}
