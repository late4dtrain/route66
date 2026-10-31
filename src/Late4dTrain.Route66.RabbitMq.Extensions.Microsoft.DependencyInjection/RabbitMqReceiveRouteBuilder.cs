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
        if (_sourceSelected)
        {
            throw new InvalidOperationException($"Receive<{_messageType.Name}>() has already selected its source.");
        }

        if (_registration is null)
        {
            _registration = new Route66HandlerRegistration(_messageType);
            _options.HandlerRegistrations.Add(_registration);
        }

        _registration.WithHandler<THandler>();
        return this;
    }

    // For events, the queue that this application has bound to the exchange they are published to.
    public RabbitMqReceiveQueueBuilder From(string queueName)
    {
        _sourceSelected = true;
        _registration?.Complete();
        var route = new RabbitMqReceiveRoute(_messageType, queueName);
        _options.ReceiveRoutes.Add(route);

        return new RabbitMqReceiveQueueBuilder(route);
    }
}
