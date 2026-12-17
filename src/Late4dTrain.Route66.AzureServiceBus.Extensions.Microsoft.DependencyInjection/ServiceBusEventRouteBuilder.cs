using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusEventRouteBuilder
{
    private readonly Type _eventType;
    private readonly Route66AzureServiceBusOptions _options;

    private bool _useSessions;
    private bool _bound;

    public ServiceBusEventRouteBuilder(Type eventType, Route66AzureServiceBusOptions options)
    {
        _eventType = eventType;
        _options = options;
    }

    /// <summary>Use the event stream key as the broker session ID for immediate and scheduled sends.</summary>
    public ServiceBusEventRouteBuilder UseSessions()
    {
        if (_bound) throw new InvalidOperationException("Select sessions before the event destination.");
        if (!_useSessions) _options.UnboundSessionRoutes++;
        _useSessions = true;
        return this;
    }

    public void To(string topicName)
    {
        if (!_bound && _useSessions) _options.UnboundSessionRoutes--;
        _bound = true;
        _options.EventRoutes.Add(new ServiceBusEventRoute(_eventType, topicName, _useSessions));
    }
}
