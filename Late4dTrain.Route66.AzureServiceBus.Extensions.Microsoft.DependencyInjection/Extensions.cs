using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Factories;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Extensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services,
        Action<Route66Options> configureOptions)
    {
        var options = new Route66Options();
        configureOptions(options);

        // Create and configure the ServiceBusRouter
        var router = new ServiceBusRouter();

        // Configure command routes
        foreach (var commandRoute in options.AzureServiceBusOptions.CommandRoutes)
        {
            router.AddCommandRoute(commandRoute.CommandType, commandRoute.TransportFactory);
        }

        // Configure event routes
        foreach (var eventRoute in options.AzureServiceBusOptions.EventRoutes)
        {
            router.AddEventRoute(eventRoute.EventType, eventRoute.TransportFactory);
        }

        // Register the router with the services
        services.AddSingleton<ICommandRouter>(router);
        services.AddSingleton<IEventRouter>(router);

        return services;
    }
}

public class Route66Options
{
    public Route66AzureServiceBusOptions AzureServiceBusOptions { get; } = new();
}

public static class Route66OptionsExtensions
{
    public static void UseAzureServiceBus(this Route66Options options, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        options.AzureServiceBusOptions.ConnectionString = connectionString;
        configureOptions(options.AzureServiceBusOptions);
    }
}

public class Route66AzureServiceBusOptions
{
    public string ConnectionString { get; set; }
    internal List<CommandRoute> CommandRoutes { get; } = new();
    internal List<EventRoute> EventRoutes { get; } = new();

    public CommandRouteBuilder Direct<TCommand>() where TCommand : ICommand
    {
        return new CommandRouteBuilder(typeof(TCommand), this);
    }

    public EventRouteBuilder Handle<TEvent>() where TEvent : IEvent
    {
        return new EventRouteBuilder(typeof(TEvent), this);
    }
}

// Builders to configure routes
public class CommandRouteBuilder
{
    private readonly Type _commandType;
    private readonly Route66AzureServiceBusOptions _options;

    public CommandRouteBuilder(Type commandType, Route66AzureServiceBusOptions options)
    {
        _commandType = commandType;
        _options = options;
    }

    public void To(string queueName)
    {
        var transportFactory = new ServiceBusCommandTransportFactory(
            _options.ConnectionString,
            queueName,
            _commandType.Name,
            new SystemTextJsonMessageSerializer());

        _options.CommandRoutes.Add(new CommandRoute
        {
            CommandType = _commandType,
            TransportFactory = transportFactory
        });
    }
}

public class EventRouteBuilder
{
    private readonly Type _eventType;
    private readonly Route66AzureServiceBusOptions _options;

    public EventRouteBuilder(Type eventType, Route66AzureServiceBusOptions options)
    {
        _eventType = eventType;
        _options = options;
    }

    public EventRouteFromBuilder From(string topicName)
    {
        return new EventRouteFromBuilder(_eventType, _options, topicName);
    }
}

public class EventRouteFromBuilder
{
    private readonly Type _eventType;
    private readonly Route66AzureServiceBusOptions _options;
    private readonly string _topicName;

    public EventRouteFromBuilder(Type eventType, Route66AzureServiceBusOptions options, string topicName)
    {
        _eventType = eventType;
        _options = options;
        _topicName = topicName;
    }

    public void With(string subscriberName)
    {
        var transportFactory = new ServiceBusEventTransportFactory(
            _options.ConnectionString,
            _topicName,
            subscriberName,
            new SystemTextJsonMessageSerializer());

        _options.EventRoutes.Add(new EventRoute
        {
            EventType = _eventType,
            TransportFactory = transportFactory
        });
    }
}

// Classes to represent routes
public class CommandRoute
{
    public Type CommandType { get; set; }
    public ICommandTransportFactory TransportFactory { get; set; }
}

public class EventRoute
{
    public Type EventType { get; set; }
    public IEventTransportFactory TransportFactory { get; set; }
}
