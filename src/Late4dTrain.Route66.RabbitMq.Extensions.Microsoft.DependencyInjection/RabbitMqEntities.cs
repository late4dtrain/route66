using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;

namespace Late4dTrain.Route66.DependencyInjection;

// What one UseRabbitMq(…).EnsureCreated() declares: every queue its routes send commands or queries to or receive from,
// every exchange they publish to or bind to, and the bindings. A queue receiving an event this call also publishes is
// bound to that event's exchange with its routing key, unless BoundTo says otherwise.
internal class RabbitMqEntities
{
    public RabbitMqEntities(Route66RabbitMqOptions options)
    {
        ConnectionString = options.ConnectionString;

        QueueNames = options.CommandRoutes.Select(route => route.QueueName)
            .Concat(options.QueryRoutes.Select(route => route.QueueName))
            .Concat(options.ReceiveRoutes.Select(route => route.QueueName))
            .Distinct()
            .ToList();

        Bindings = options.ReceiveRoutes
            .SelectMany(route => GetBindings(route, options).Select(binding => (route.QueueName, binding.ExchangeName, binding.BindingKey)))
            .Distinct()
            .ToList();

        ExchangeNames = options.EventRoutes.Select(route => route.ExchangeName)
            .Concat(Bindings.Select(binding => binding.ExchangeName))
            .Distinct()
            .ToList();

        UnboundEventQueueNames = options.ReceiveRoutes
            .Where(route => typeof(IEvent).IsAssignableFrom(route.MessageType))
            .Select(route => route.QueueName)
            .Where(queueName => Bindings.All(binding => binding.QueueName != queueName))
            .Distinct()
            .ToList();
    }

    public string ConnectionString { get; }
    public IReadOnlyList<string> QueueNames { get; }
    public IReadOnlyList<string> ExchangeNames { get; }
    public IReadOnlyList<(string QueueName, string ExchangeName, string BindingKey)> Bindings { get; }

    // Queues that receive events but aren't bound to any exchange, so nothing published reaches them.
    public IReadOnlyList<string> UnboundEventQueueNames { get; }

    private static IEnumerable<RabbitMqBinding> GetBindings(RabbitMqReceiveRoute route, Route66RabbitMqOptions options)
    {
        if (route.Bindings.Count > 0)
        {
            return route.Bindings;
        }

        return options.EventRoutes
            .Where(eventRoute => eventRoute.EventType == route.MessageType)
            .Select(eventRoute => new RabbitMqBinding(eventRoute.ExchangeName, eventRoute.RoutingKey));
    }
}
