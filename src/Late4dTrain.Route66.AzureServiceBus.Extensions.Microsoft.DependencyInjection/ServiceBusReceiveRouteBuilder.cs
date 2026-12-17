using System;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.DependencyInjection;

public class ServiceBusReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66AzureServiceBusOptions _options;
    private Route66HandlerRegistration? _registration;
    private bool _sourceSelected;
    private bool _useSessions;
    private string? _recoveryEndpoint;
    private bool _importDeadLetters;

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

    /// <summary>Restrict event handlers and delivery identity to this logical subscriber.</summary>
    public ServiceBusReceiveRouteBuilder Endpoint(string name)
    {
        Registration().Endpoint(name);
        return this;
    }

    /// <summary>Create the handler from the current attempt's scope.</summary>
    public ServiceBusReceiveRouteBuilder WithHandler<THandler>(Func<IServiceProvider, THandler> factory) where THandler : class
    {
        Registration().WithHandler(factory);
        return this;
    }

    /// <summary>Process one event at a time per stream, concurrently across sessions.</summary>
    public ServiceBusReceiveRouteBuilder UseSessions()
    {
        Receiving.ReceivableMessages.EnsureEvent(_messageType);
        Registration();
        if (!_useSessions) _options.UnboundSessionRoutes++;
        _useSessions = true;
        return this;
    }

    /// <summary>Fail startup if this event has no registered subscriber.</summary>
    public ServiceBusReceiveRouteBuilder RequireHandler()
    {
        Registration().RequireHandler();
        return this;
    }

    /// <summary>Enable durable handoff for this receiver. Use the same stable ID on every replica.</summary>
    public ServiceBusReceiveRouteBuilder DurableRetry(string endpointId, bool importDeadLetters = false)
    {
        if (_recoveryEndpoint is not null)
        {
            throw new InvalidOperationException("Configure DurableRetry once per receive route.");
        }
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            throw new ArgumentException("A stable recovery endpoint ID is required.", nameof(endpointId));
        }
        Registration();
        _options.UnboundRecoveryRoutes++;
        _recoveryEndpoint = endpointId;
        _importDeadLetters = importDeadLetters;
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
        CompleteRoute();
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, queueName, null, _registration?.RequiresHandler == true,
            _recoveryEndpoint, _importDeadLetters, _registration?.EndpointName, _useSessions));
    }

    // Each subscription gets its own copy of every event published to the topic. Queries can't come this way: each
    // subscription would answer.
    public void From(string topicName, string subscriptionName)
    {
        if (QueryTypes.TryGetResultType(_messageType, out _))
        {
            throw new InvalidOperationException($"{_messageType.FullName} is a query, which is received from a queue, not from a topic subscription.");
        }

        CompleteRoute();
        _options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(_messageType, topicName, subscriptionName, _registration?.RequiresHandler == true,
            _recoveryEndpoint, _importDeadLetters, _registration?.EndpointName, _useSessions));
    }

    private void CompleteRoute()
    {
        if (!_sourceSelected && _recoveryEndpoint is not null)
        {
            _options.UnboundRecoveryRoutes--;
        }
        if (!_sourceSelected && _useSessions) _options.UnboundSessionRoutes--;
        _sourceSelected = true;
        _registration?.Complete();
    }
}
