using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66RabbitMqOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public QueryReplyPolicy? Replies { get; set; }
    /// <summary>Require an explicit allowlist or deny all replies on untrusted routes.</summary>
    public RabbitMqReplyOptions? StrictReplies { get; set; }
    internal ConnectionFactory? Factory { get; set; }
    // Explicit capacity settings and pooled channels belong to this registration's snapshot.
    internal object ClientKey => Factory is null && PublisherPool.Size == 0 && Capacity is null ? ConnectionString : this;
    internal (string Host, int Port, string VirtualHost)? FactoryEndpoint { get; private set; }

    internal static (string Host, int Port, string VirtualHost) EndpointOf(ConnectionFactory factory)
        => (factory.HostName.ToUpperInvariant(), factory.Endpoint.Port, factory.VirtualHost);
    public IMessageSerializer Serializer { get; set; } = new SystemTextJsonMessageSerializer();
    internal List<RabbitMqCommandRoute> CommandRoutes { get; } = new();
    internal List<RabbitMqEventRoute> EventRoutes { get; } = new();
    internal List<RabbitMqQueryRoute> QueryRoutes { get; } = new();
    internal List<RabbitMqReceiveRoute> ReceiveRoutes { get; } = new();
    internal List<Route66HandlerRegistration> HandlerRegistrations { get; } = new();
    internal int UnboundRecoveryRoutes { get; set; }

    // Prefetch follows concurrency unless the queue's unacknowledged delivery budget is explicit.
    public ushort MaxConcurrentMessages { get; set; } = 1;
    public ushort? PrefetchCount { get; set; }
    public RabbitMqPublisherPoolOptions PublisherPool { get; set; } = new();
    public BrokerCapacityOptions? Capacity { get; set; }

    // Maximum reply wait after publication. The remaining total budget may shorten the wait and request TTL.
    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional lifetime and outstanding request limits for this registration's reply channel.</summary>
    public BrokerQueryOptions? QueryLimits { get; set; }

    // Router factories and provisioning resolve later. Keep their configuration independent
    // of options and route builders retained by the application.
    internal Route66RabbitMqOptions Snapshot()
    {
        if (Factory is not null && !string.IsNullOrEmpty(ConnectionString))
            throw new InvalidOperationException("Choose either a RabbitMQ factory or a connection string.");
        if (PrefetchCount == 0)
            throw new InvalidOperationException("PrefetchCount must be at least 1. Zero would permit unlimited deliveries.");
        if (UnboundRecoveryRoutes > 0)
        {
            throw new InvalidOperationException("A DurableRetry route needs a source. Call From(...).");
        }

        var snapshot = new Route66RabbitMqOptions
        {
            ConnectionString = ConnectionString,
            Factory = Factory,
            FactoryEndpoint = Factory is null ? null : EndpointOf(Factory),
            Replies = StrictReplies?.Snapshot(Replies) ?? Replies,
            Serializer = Serializer,
            MaxConcurrentMessages = MaxConcurrentMessages,
            PrefetchCount = PrefetchCount,
            PublisherPool = PublisherPool?.Snapshot() ?? throw new InvalidOperationException("PublisherPool must be specified."),
            Capacity = Capacity?.Snapshot(),
            QueryTimeout = QueryTimeout,
            QueryLimits = QueryLimits?.Snapshot()
        };
        snapshot.CommandRoutes.AddRange(CommandRoutes);
        snapshot.EventRoutes.AddRange(EventRoutes);
        snapshot.QueryRoutes.AddRange(QueryRoutes);
        foreach (var route in ReceiveRoutes)
        {
            var copy = new RabbitMqReceiveRoute(route.MessageType, route.QueueName, route.RequireHandler,
                route.RecoveryEndpoint, route.DeadLetterQueue, route.EndpointName);
            copy.Bindings.AddRange(route.Bindings);
            snapshot.ReceiveRoutes.Add(copy);
        }
        foreach (var registration in HandlerRegistrations)
        {
            snapshot.HandlerRegistrations.Add(registration.Snapshot());
        }
        return snapshot;
    }

    public RabbitMqCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new RabbitMqCommandRouteBuilder(typeof(TCommand), this);
    }

    public RabbitMqEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new RabbitMqEventRouteBuilder(typeof(TEvent), this);
    }

    // Sends the query to the queue of the application that answers it, and waits for the answer, which comes back through
    // RabbitMQ's direct reply-to; there's no queue to create for answers.
    public RabbitMqQueryRouteBuilder Query<TQuery>() where TQuery : IMessage
    {
        QueryTypes.GetResultType(typeof(TQuery), $"Query<{typeof(TQuery).Name}>()");

        return new RabbitMqQueryRouteBuilder(typeof(TQuery), this);
    }

    // Handles TMessage when it arrives on a queue: a command with its one handler, an event with all of its handlers, and
    // a query with its one handler, whose answer goes back to the application that asked.
    public RabbitMqReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        ReceivableMessages.EnsureReceivable(typeof(TMessage));
        return new RabbitMqReceiveRouteBuilder(typeof(TMessage), this);
    }
}
