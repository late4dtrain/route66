using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Serialization.SystemTextJson;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66AzureServiceBusOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public IMessageSerializer Serializer { get; set; } = new SystemTextJsonMessageSerializer();
    internal List<ServiceBusCommandRoute> CommandRoutes { get; } = new();
    internal List<ServiceBusEventRoute> EventRoutes { get; } = new();

    public ServiceBusCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new ServiceBusCommandRouteBuilder(typeof(TCommand), this);
    }

    public ServiceBusEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new ServiceBusEventRouteBuilder(typeof(TEvent), this);
    }
}
