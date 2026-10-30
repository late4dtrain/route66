using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66Builder
{
    private readonly Route66RouteRegistry _routes;
    private readonly List<Action> _registrationChecks = new();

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

    // Names message types without a [MessageType] attribute as the prefix plus the class name in snake_case, e.g.
    // "com.late4dtrain" names DinnerIsReady "com.late4dtrain.dinner_is_ready". Without it, they're sent under their full
    // .NET name. Shared by every AddRoute66 call.
    public string? MessageTypePrefix
    {
        get => _routes.MessageTypePrefix;
        set => _routes.MessageTypePrefix = value;
    }

    // Runs check once this AddRoute66 call's configuration has finished, so the order of the Use… calls inside it doesn't
    // matter: a saga registered after the transport that routes its messages still counts as their handler.
    public void AddRegistrationCheck(Action check)
    {
        _registrationChecks.Add(check);
    }

    internal void RunRegistrationChecks()
    {
        foreach (var check in _registrationChecks)
        {
            check();
        }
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
