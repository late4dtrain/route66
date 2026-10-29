using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66AzureServiceBusOptions
{
    public string ConnectionString { get; set; } = string.Empty;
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
