using System;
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
    internal List<ServiceBusReceiveRoute> ReceiveRoutes { get; } = new();

    // How many received messages each queue or subscription handles at once.
    public int MaxConcurrentMessages { get; set; } = 1;

    public ServiceBusCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new ServiceBusCommandRouteBuilder(typeof(TCommand), this);
    }

    public ServiceBusEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new ServiceBusEventRouteBuilder(typeof(TEvent), this);
    }

    // Handles TMessage when it arrives on a queue or subscription: a command with its one handler, an event with all of
    // its handlers. Queries can't be received.
    public ServiceBusReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        if (!typeof(ICommand).IsAssignableFrom(typeof(TMessage)) && !typeof(IEvent).IsAssignableFrom(typeof(TMessage)))
        {
            throw new InvalidOperationException($"Only commands and events can be received; {typeof(TMessage).FullName} is neither.");
        }

        return new ServiceBusReceiveRouteBuilder(typeof(TMessage), this);
    }
}
