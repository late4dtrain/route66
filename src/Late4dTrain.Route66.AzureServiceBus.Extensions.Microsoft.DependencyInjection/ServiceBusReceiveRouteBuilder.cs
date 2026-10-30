using System;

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

    // Each subscription gets its own copy of every event published to the topic.
    public void From(string topicName, string subscriptionName)
    {
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, topicName, subscriptionName));
    }
}
