using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Serialization.SystemTextJson;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66RabbitMqOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public IMessageSerializer Serializer { get; set; } = new SystemTextJsonMessageSerializer();
    internal List<RabbitMqCommandRoute> CommandRoutes { get; } = new();
    internal List<RabbitMqEventRoute> EventRoutes { get; } = new();

    public RabbitMqCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new RabbitMqCommandRouteBuilder(typeof(TCommand), this);
    }

    public RabbitMqEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new RabbitMqEventRouteBuilder(typeof(TEvent), this);
    }
}
