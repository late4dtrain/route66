using System;
using Late4dTrain.Route66.Abstractions.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66Builder
{
    private readonly Route66RouteRegistry _routes;

    internal Route66Builder(IServiceCollection services, Route66RouteRegistry routes)
    {
        Services = services;
        _routes = routes;
    }

    public IServiceCollection Services { get; }

    // Identifies this application as the sender of its messages (the CloudEvents source), e.g.
    // new Uri("https://late4dtrain.com/dinners"). Defaults to the entry assembly's name. Shared by every AddRoute66 call.
    public Uri? Source
    {
        get => _routes.Source;
        set => _routes.Source = value;
    }

    // Each transport factory runs once, when the router is first resolved.
    public void AddCommandRoute(Type commandType, Func<IServiceProvider, ICommandTransport> transportFactory)
    {
        _routes.AddCommandRoute(commandType, transportFactory);
    }

    public void AddEventRoute(Type eventType, Func<IServiceProvider, IEventTransport> transportFactory)
    {
        _routes.AddEventRoute(eventType, transportFactory);
    }

    public void AddQueryRoute(Type queryType, Func<IServiceProvider, IQueryTransport> transportFactory)
    {
        _routes.AddQueryRoute(queryType, transportFactory);
    }
}
