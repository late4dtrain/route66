using System;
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
    internal List<RabbitMqReceiveRoute> ReceiveRoutes { get; } = new();

    // How many received messages each queue handles at once; also the number unacknowledged messages it prefetches.
    public ushort MaxConcurrentMessages { get; set; } = 1;

    public RabbitMqCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new RabbitMqCommandRouteBuilder(typeof(TCommand), this);
    }

    public RabbitMqEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new RabbitMqEventRouteBuilder(typeof(TEvent), this);
    }

    // Handles TMessage when it arrives on a queue: a command with its one handler, an event with all of its handlers.
    // Queries can't be received.
    public RabbitMqReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        if (!typeof(ICommand).IsAssignableFrom(typeof(TMessage)) && !typeof(IEvent).IsAssignableFrom(typeof(TMessage)))
        {
            throw new InvalidOperationException($"Only commands and events can be received; {typeof(TMessage).FullName} is neither.");
        }

        return new RabbitMqReceiveRouteBuilder(typeof(TMessage), this);
    }
}
