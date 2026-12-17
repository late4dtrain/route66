using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66RabbitMqOptions _options;
    private Route66HandlerRegistration? _registration;
    private bool _sourceSelected;
    private string? _recoveryEndpoint;
    private string? _deadLetterQueue;

    public RabbitMqReceiveRouteBuilder(Type messageType, Route66RabbitMqOptions options)
    {
        _messageType = messageType;
        _options = options;
    }

    public RabbitMqReceiveRouteBuilder WithHandler<THandler>() where THandler : class
    {
        Registration().WithHandler<THandler>();
        return this;
    }

    /// <summary>Restrict event handlers and delivery identity to this logical subscriber.</summary>
    public RabbitMqReceiveRouteBuilder Endpoint(string name)
    {
        Registration().Endpoint(name);
        return this;
    }

    /// <summary>Create the handler from the current attempt's scope.</summary>
    public RabbitMqReceiveRouteBuilder WithHandler<THandler>(Func<IServiceProvider, THandler> factory) where THandler : class
    {
        Registration().WithHandler(factory);
        return this;
    }

    /// <summary>Fail startup if this event has no registered subscriber.</summary>
    public RabbitMqReceiveRouteBuilder RequireHandler()
    {
        Registration().RequireHandler();
        return this;
    }

    /// <summary>Enable durable handoff for this receiver. Use the same stable ID on every replica.</summary>
    public RabbitMqReceiveRouteBuilder DurableRetry(string endpointId, string? deadLetterQueue = null)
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
        _deadLetterQueue = deadLetterQueue;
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

    // For events, the queue that this application has bound to the exchange they are published to.
    public RabbitMqReceiveQueueBuilder From(string queueName)
    {
        CompleteRoute();
        var route = new RabbitMqReceiveRoute(_messageType, queueName, _registration?.RequiresHandler == true,
            _recoveryEndpoint, _deadLetterQueue, _registration?.EndpointName);
        _options.ReceiveRoutes.Add(route);

        return new RabbitMqReceiveQueueBuilder(route);
    }

    private void CompleteRoute()
    {
        if (!_sourceSelected && _recoveryEndpoint is not null)
        {
            _options.UnboundRecoveryRoutes--;
        }
        _sourceSelected = true;
        _registration?.Complete();
    }
}
