using System;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66AzureServiceBusOptions _options;
    private Route66HandlerRegistration? _registration;
    private bool _sourceSelected;

    public ServiceBusReceiveRouteBuilder(Type messageType, Route66AzureServiceBusOptions options)
    {
        _messageType = messageType;
        _options = options;
    }

    public ServiceBusReceiveRouteBuilder WithHandler<THandler>() where THandler : class
    {
        Registration().WithHandler<THandler>();
        return this;
    }

    /// <summary>Fail startup if this event has no registered subscriber.</summary>
    public ServiceBusReceiveRouteBuilder RequireHandler()
    {
        Registration().RequireHandler();
        return this;
    }

    private Route66HandlerRegistration Registration()
    {
        if (_sourceSelected)
        {
            throw new InvalidOperationException($"Receive<{_messageType.Name}>() has already selected its source.");
        }

        if (_registration is null)
        {
            _registration = new Route66HandlerRegistration(_messageType);
            _options.HandlerRegistrations.Add(_registration);
        }

        return _registration;
    }

    public void From(string queueName)
    {
        _sourceSelected = true;
        _registration?.Complete();
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, queueName, null, _registration?.RequiresHandler == true));
    }

    // Each subscription gets its own copy of every event published to the topic. Queries can't come this way: each
    // subscription would answer.
    public void From(string topicName, string subscriptionName)
    {
        if (QueryTypes.TryGetResultType(_messageType, out _))
        {
            throw new InvalidOperationException($"{_messageType.FullName} is a query, which is received from a queue, not from a topic subscription.");
        }

        _sourceSelected = true;
        _registration?.Complete();
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, topicName, subscriptionName, _registration?.RequiresHandler == true));
    }
}
