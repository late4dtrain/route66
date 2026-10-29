using System;
using Late4dTrain.Route66.AzureServiceBus;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusEventRouteBuilder
{
    private readonly Type _eventType;
    private readonly Route66AzureServiceBusOptions _options;

    public ServiceBusEventRouteBuilder(Type eventType, Route66AzureServiceBusOptions options)
    {
        _eventType = eventType;
        _options = options;
    }

    public void To(string topicName)
    {
        var transportFactory = new ServiceBusEventTransportFactory(
            _options.ConnectionString,
            topicName,
            _eventType.Name,
            new SystemTextJsonMessageSerializer());

        _options.EventRoutes.Add(new ServiceBusEventRoute(_eventType, transportFactory));
    }
}
