namespace Late4dTrain.Route66.DependencyInjection;

// Returned by Receive<TMessage>().From(queueName), to say which exchanges the queue is bound to.
public class RabbitMqReceiveQueueBuilder
{
    private readonly RabbitMqReceiveRoute _route;

    internal RabbitMqReceiveQueueBuilder(RabbitMqReceiveRoute route)
    {
        _route = route;
    }

    // Binds the queue to the exchange when EnsureCreated() runs, creating the exchange if it doesn't exist; without
    // EnsureCreated() it does nothing. Needed for an event that another application publishes: when this application
    // publishes the event itself, EnsureCreated() binds the queue with the publishing route's exchange and routing key.
    // The default binding key "#" matches every routing key. Call it again to bind to more than one exchange or key.
    public RabbitMqReceiveQueueBuilder BoundTo(string exchangeName, string bindingKey = "#")
    {
        _route.Bindings.Add(new RabbitMqBinding(exchangeName, bindingKey));

        return this;
    }
}
