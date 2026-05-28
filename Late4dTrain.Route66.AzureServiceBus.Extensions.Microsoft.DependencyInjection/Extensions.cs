using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Factories;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.DependencyInjection.Abstractions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Extensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services,
        Action<Route66Options> configureOptions)
    {
        var options = new Route66Options(
            new Route66OptionsContext(services)
        );

        configureOptions(options);

        return services;
    }
}

public class Route66OptionsContext : IRoute66OptionsContext
{
    public Route66OptionsContext(IServiceCollection services)
    {
        Services = services;
        AzureServiceBusOptions = new Route66AzureServiceBusOptions();
    }

    public IServiceCollection Services { get; }
    public Route66AzureServiceBusOptions AzureServiceBusOptions { get; }
}

public class Route66AzureServiceBusOptionsContext : IRoute66OptionsContext
{
    public Route66AzureServiceBusOptionsContext(IServiceCollection services, Route66AzureServiceBusOptions options)
    {
        Services = services;
        Options = options;
    }

    public IServiceCollection Services { get; set; }
    public Route66AzureServiceBusOptions Options { get; set; }
}

public static class Route66OptionsExtensions
{
    public static void UseAzureServiceBus(this Route66Options options, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        var context = options.Context as Route66OptionsContext;
        if (context is null)
            throw new InvalidOperationException("Azure Service Bus options context is required.");

        context.AzureServiceBusOptions.ConnectionString = connectionString;

        configureOptions(context.AzureServiceBusOptions);
        var router = new ServiceBusRouter();

        // Configure command routes
        foreach (var commandRoute in context.AzureServiceBusOptions.CommandRoutes)
        {
            router.AddCommandRoute(commandRoute.CommandType, commandRoute.TransportFactory);
        }

        // Configure event routes
        foreach (var eventRoute in context.AzureServiceBusOptions.EventRoutes)
        {
            router.AddEventRoute(eventRoute.EventType, eventRoute.TransportFactory);
        }

        // Register the router with the services
        context.Services.AddSingleton<ICommandRouter>(router);
        context.Services.AddSingleton<IEventRouter>(router);
        context.Services.AddSingleton<IBrokeredRouter>(router);

        context.AzureServiceBusOptions.ConnectionString = connectionString;
        configureOptions(context.AzureServiceBusOptions);
    }

}

public class Route66AzureServiceBusOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    internal List<CommandRoute> CommandRoutes { get; } = new();
    internal List<EventRoute> EventRoutes { get; } = new();

    public CommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new CommandRouteBuilder(typeof(TCommand), this);
    }

    public EventRouteBuilder Publish<TEvent>() where TEvent : IEvent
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

        _options.CommandRoutes.Add(new CommandRoute(_commandType, transportFactory));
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

    public void To(string topicName)
    {
        var transportFactory = new ServiceBusEventTransportFactory(
            _options.ConnectionString,
            topicName,
            _eventType.Name,
            new SystemTextJsonMessageSerializer());

        _options.EventRoutes.Add(new EventRoute(_eventType, transportFactory));
    }
}

// Classes to represent routes
public class CommandRoute
{
    public CommandRoute(Type commandType, ICommandTransportFactory transportFactory)
    {
        CommandType = commandType;
        TransportFactory = transportFactory;
    }

    public Type CommandType { get; }
    public ICommandTransportFactory TransportFactory { get; }
}

public class EventRoute
{
    public EventRoute(Type eventType, IEventTransportFactory transportFactory)
    {
        EventType = eventType;
        TransportFactory = transportFactory;
    }

    public Type EventType { get; }
    public IEventTransportFactory TransportFactory { get; }
}
