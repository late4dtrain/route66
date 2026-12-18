using System;
using System.Collections.Generic;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;

namespace Late4dTrain.Route66.DependencyInjection;

public class Route66AzureServiceBusOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public Action<ServiceBusClientOptions>? ConfigureClient { get; set; }
    public QueryReplyPolicy? Replies { get; set; }
    /// <summary>Require an explicit allowlist or deny all replies on untrusted routes.</summary>
    public ServiceBusReplyOptions? StrictReplies { get; set; }
    internal string? Namespace { get; set; }
    internal Func<IServiceProvider, TokenCredential>? Credential { get; set; }

    // Existing unmodified connection strings share clients. All other registrations have their own identity.
    internal object ClientKey => Credential is null && ConfigureClient is null ? ConnectionString : this;
    public IMessageSerializer Serializer { get; set; } = new SystemTextJsonMessageSerializer();
    internal List<ServiceBusCommandRoute> CommandRoutes { get; } = new();
    internal List<ServiceBusEventRoute> EventRoutes { get; } = new();
    internal List<ServiceBusQueryRoute> QueryRoutes { get; } = new();
    internal List<ServiceBusReceiveRoute> ReceiveRoutes { get; } = new();
    internal List<Route66HandlerRegistration> HandlerRegistrations { get; } = new();
    internal int UnboundSessionRoutes { get; set; }
    internal int UnboundRecoveryRoutes { get; set; }

    // How many received messages each queue or subscription handles at once.
    public int MaxConcurrentMessages { get; set; } = 1;

    /// <summary>Extra locked deliveries buffered by each business receiver. Zero disables prefetch.</summary>
    public int PrefetchCount { get; set; }

    /// <summary>Optional local admission and circuit limits per sending queue or topic in this registration.</summary>
    public BrokerCapacityOptions? Capacity { get; set; }

    // The session-enabled queue the answers to this application's queries come back to; each instance of the application
    // receives its own session of it. Required with Query routes. EnsureCreated() creates it with sessions.
    public string? AnswerQueue { get; set; }

    // Maximum reply wait after publication. The remaining total budget may shorten the wait and request TTL.
    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional lifetime and outstanding request limits for this registration's answer session.</summary>
    public BrokerQueryOptions? QueryLimits { get; set; }

    // Router factories and provisioning resolve later. Keep their configuration independent
    // of options and route builders retained by the application.
    internal Route66AzureServiceBusOptions Snapshot()
    {
        if (Credential is not null && !string.IsNullOrEmpty(ConnectionString))
            throw new InvalidOperationException("Choose either a token credential or a connection string.");
        if (MaxConcurrentMessages < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentMessages), "At least one concurrent handler is required.");
        if (PrefetchCount is < 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(PrefetchCount), "Choose a prefetch count from 0 to 65535.");
        if (UnboundRecoveryRoutes > 0)
        {
            throw new InvalidOperationException("A DurableRetry route needs a source. Call From(...).");
        }

        if (UnboundSessionRoutes > 0)
        {
            throw new InvalidOperationException("A UseSessions route needs a source or destination. Call From(...) or To(...).");
        }

        var snapshot = new Route66AzureServiceBusOptions
        {
            ConnectionString = ConnectionString,
            Namespace = Namespace,
            Credential = Credential,
            ConfigureClient = ConfigureClient,
            Replies = StrictReplies?.Snapshot(Replies) ?? Replies,
            Serializer = Serializer,
            MaxConcurrentMessages = MaxConcurrentMessages,
            PrefetchCount = PrefetchCount,
            Capacity = Capacity?.Snapshot(),
            AnswerQueue = AnswerQueue,
            QueryTimeout = QueryTimeout,
            QueryLimits = QueryLimits?.Snapshot()
        };
        snapshot.CommandRoutes.AddRange(CommandRoutes);
        snapshot.EventRoutes.AddRange(EventRoutes);
        snapshot.QueryRoutes.AddRange(QueryRoutes);
        snapshot.ReceiveRoutes.AddRange(ReceiveRoutes);
        foreach (var registration in HandlerRegistrations)
        {
            snapshot.HandlerRegistrations.Add(registration.Snapshot());
        }
        return snapshot;
    }

    public ServiceBusCommandRouteBuilder Send<TCommand>() where TCommand : ICommand
    {
        return new ServiceBusCommandRouteBuilder(typeof(TCommand), this);
    }

    public ServiceBusEventRouteBuilder Publish<TEvent>() where TEvent : IEvent
    {
        return new ServiceBusEventRouteBuilder(typeof(TEvent), this);
    }

    // Sends the query to the queue of the application that answers it, and waits for the answer on AnswerQueue.
    public ServiceBusQueryRouteBuilder Query<TQuery>() where TQuery : IMessage
    {
        QueryTypes.GetResultType(typeof(TQuery), $"Query<{typeof(TQuery).Name}>()");

        return new ServiceBusQueryRouteBuilder(typeof(TQuery), this);
    }

    // Handles TMessage when it arrives on a queue or subscription: a command with its one handler, an event with all of
    // its handlers, and a query, from a queue, with its one handler, whose answer goes back to the application that asked.
    public ServiceBusReceiveRouteBuilder Receive<TMessage>() where TMessage : IMessage
    {
        ReceivableMessages.EnsureReceivable(typeof(TMessage));
        return new ServiceBusReceiveRouteBuilder(typeof(TMessage), this);
    }
}
