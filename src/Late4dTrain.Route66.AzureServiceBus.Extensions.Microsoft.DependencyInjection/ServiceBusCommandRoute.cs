using System;
using Late4dTrain.Route66.Abstractions.Factories;

namespace Late4dTrain.Route66.DependencyInjection;

internal class ServiceBusCommandRoute
{
    public ServiceBusCommandRoute(Type commandType, ICommandTransportFactory transportFactory)
    {
        CommandType = commandType;
        TransportFactory = transportFactory;
    }

    public Type CommandType { get; }
    public ICommandTransportFactory TransportFactory { get; }
}
