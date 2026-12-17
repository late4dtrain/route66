using System;

namespace Late4dTrain.Route66.DependencyInjection;

public class RabbitMqReceiveRouteBuilder
{
    private readonly Type _messageType;
    private readonly Route66RabbitMqOptions _options;
    private Route66HandlerRegistration? _registration;
    private bool _sourceSelected;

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

    /// <summary>Fail startup if this event has no registered subscriber.</summary>
    public RabbitMqReceiveRouteBuilder RequireHandler()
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

    // For events, the queue that this application has bound to the exchange they are published to.
    public RabbitMqReceiveQueueBuilder From(string queueName)
    {
        _sourceSelected = true;
        _registration?.Complete();
        var route = new RabbitMqReceiveRoute(_messageType, queueName, _registration?.RequiresHandler == true);
        _options.ReceiveRoutes.Add(route);

        return new RabbitMqReceiveQueueBuilder(route);
    }
}
