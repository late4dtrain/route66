using System;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66AzureServiceBusOptions _options;

    public ServiceBusReceiveRouteBuilder(Type messageType, Route66AzureServiceBusOptions options)
    {
        _messageType = messageType;
        _options = options;
    }

    public void From(string queueName)
    {
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, queueName, null));
    }

    // Each subscription gets its own copy of every event published to the topic. Queries can't come this way: each
    // subscription would answer.
    public void From(string topicName, string subscriptionName)
    {
        if (QueryTypes.TryGetResultType(_messageType, out _))
        {
            throw new InvalidOperationException($"{_messageType.FullName} is a query, which is received from a queue, not from a topic subscription.");
        }

        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, topicName, subscriptionName));
    }
}
