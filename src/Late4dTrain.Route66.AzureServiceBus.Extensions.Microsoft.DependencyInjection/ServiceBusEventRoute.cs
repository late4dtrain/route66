using System;
using Late4dTrain.Route66.Abstractions.Factories;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusEventRoute
{
    public ServiceBusEventRoute(Type eventType, IEventTransportFactory transportFactory)
    {
        EventType = eventType;
        TransportFactory = transportFactory;
    }

    public Type EventType { get; }
    public IEventTransportFactory TransportFactory { get; }
}
