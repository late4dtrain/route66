using System;
using System.Collections.Generic;
using System.Linq;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ServiceBusRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseAzureServiceBus reads when it isn't given a connection string.
    public const string ConfigurationSection = "AzureServiceBus";

    // Returns a builder for what else to do with the namespace, such as EnsureCreated().
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
        => Register(builder, new Route66AzureServiceBusOptions { ConnectionString = connectionString }, configureOptions);

    /// <summary>Use an application-owned credential for data-plane operations.</summary>
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, string fullyQualifiedNamespace,
        TokenCredential credential, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        if (credential is null) throw new ArgumentNullException(nameof(credential));
        return builder.UseAzureServiceBus(fullyQualifiedNamespace, _ => credential, configureOptions);
    }

    /// <summary>Resolve a credential once per provider and registration when constructing the data client.</summary>
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, string fullyQualifiedNamespace,
        Func<IServiceProvider, TokenCredential> credentialFactory, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        if (string.IsNullOrWhiteSpace(fullyQualifiedNamespace) || fullyQualifiedNamespace.Length > 253 ||
            !fullyQualifiedNamespace.Contains('.') || Uri.CheckHostName(fullyQualifiedNamespace) != UriHostNameType.Dns ||
            fullyQualifiedNamespace.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))))
            throw new ArgumentException("Supply a fully qualified Service Bus namespace host.", nameof(fullyQualifiedNamespace));

        return Register(builder, new Route66AzureServiceBusOptions
        {
            Namespace = fullyQualifiedNamespace,
            Credential = credentialFactory ?? throw new ArgumentNullException(nameof(credentialFactory))
        }, configureOptions);
    }

    private static Route66AzureServiceBusBuilder Register(Route66Builder builder, Route66AzureServiceBusOptions options,
        Action<Route66AzureServiceBusOptions> configureOptions)
    {
        configureOptions(options);
        options = options.Snapshot();
        builder.WhenRegisteringHandlers(() => Route66HandlerRegistration.RegisterAll(builder.Services, options.HandlerRegistrations));
        AddRoutes(builder, options);

        return new Route66AzureServiceBusBuilder(builder.Services, options);
    }

    // Reads the connection string, settings and routes from the AzureServiceBus section of the configuration given to
    // AddRoute66, e.g. Route66:AzureServiceBus. configureOptions can add to them in code.
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, Action<Route66AzureServiceBusOptions>? configureOptions = null)
    {
        var section = builder.Configuration?.GetSection(ConfigurationSection) ?? throw new InvalidOperationException(
            "UseAzureServiceBus without a connection string reads its settings from configuration, but AddRoute66 wasn't given any. " +
            "Call AddRoute66(configuration.GetSection(\"Route66\"), …), or pass UseAzureServiceBus a connection string.");

        return builder.UseAzureServiceBus(section, configureOptions);
    }

    // The same, from any section: for a second namespace, say. The section holds:
    // - ConnectionString (required), MaxConcurrentMessages, PrefetchCount, Capacity, AnswerQueue, QueryTimeout, QueryLimits, StrictReplies and EnsureCreated;
    // - Send: entries of MessageType and Queue;
    // - Publish: entries of MessageType and Topic;
    // - Query: entries of MessageType and Queue;
    // - Receive: entries of MessageType, optional RequireHandler, and Queue, or Topic and Subscription.
    // MessageType is the message's CloudEvents type name; see Route66Builder.GetMessageType.
    public static Route66AzureServiceBusBuilder UseAzureServiceBus(this Route66Builder builder, IConfiguration section, Action<Route66AzureServiceBusOptions>? configureOptions = null)
    {
        section.EnsureOnlyKnownSettings("ConnectionString", "MaxConcurrentMessages", "PrefetchCount", "Capacity", "AnswerQueue", "QueryTimeout", "QueryLimits", "StrictReplies", "EnsureCreated", "Send", "Publish", "Query", "Receive");
        var options = new Route66AzureServiceBusOptions
        {
            ConnectionString = section.GetRequiredSetting("ConnectionString"),
            Capacity = section.GetBrokerCapacity(),
            StrictReplies = ServiceBusReplyOptions.Read(section),
            QueryLimits = section.GetBrokerQueryLimits()
        };

        if (section.GetOptionalSetting("PrefetchCount") is not null)
        {
            options.PrefetchCount = section.GetValue<int>("PrefetchCount");
        }

        if (section.GetOptionalSetting("MaxConcurrentMessages") is not null)
        {
            options.MaxConcurrentMessages = section.GetValue<int>("MaxConcurrentMessages");
        }

        if (section["AnswerQueue"] is { Length: > 0 } answerQueue)
        {
            options.AnswerQueue = answerQueue;
        }

        if (section.GetValue<TimeSpan?>("QueryTimeout") is { } queryTimeout)
        {
            options.QueryTimeout = queryTimeout;
        }

        // A callback may narrow configured permissions, including by editing the original array.
        var configuredQueues = options.StrictReplies?.Queues.ToArray();
        configureOptions?.Invoke(options);
        if (configuredQueues is not null && (options.StrictReplies?.Queues is not { } queues ||
            queues.Except(configuredQueues, StringComparer.Ordinal).Any()))
            throw new InvalidOperationException("The registration cannot disable StrictReplies or add reply destinations beyond configuration.");
        options = options.Snapshot();
        builder.WhenRegisteringHandlers(() => Route66HandlerRegistration.RegisterAll(builder.Services, options.HandlerRegistrations));

        // Routes name message types by their CloudEvents type, which only settles once AddRoute66's callback has finished.
        builder.WhenConfigured(() =>
        {
            AddConfiguredRoutes(builder, section, options);
            AddRoutes(builder, options);
        });

        var serviceBus = new Route66AzureServiceBusBuilder(builder.Services, options);
        if (section.GetValue<bool>("EnsureCreated"))
        {
            serviceBus.EnsureCreated();
        }

        return serviceBus;
    }

    private static void AddConfiguredRoutes(Route66Builder builder, IConfiguration section, Route66AzureServiceBusOptions options)
    {
        foreach (var route in section.GetEntries("Send"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue");
            var commandType = GetMessageType(builder, route, typeof(ICommand), "a command");
            options.CommandRoutes.Add(new ServiceBusCommandRoute(commandType, route.GetRequiredSetting("Queue")));
        }

        foreach (var route in section.GetEntries("Publish"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Topic", "UseSessions");
            var eventType = GetMessageType(builder, route, typeof(IEvent), "an event");
            options.EventRoutes.Add(new ServiceBusEventRoute(eventType, route.GetRequiredSetting("Topic"), route.GetOptionalFlag("UseSessions")));
        }

        foreach (var route in section.GetEntries("Query"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue");
            var queryType = GetMessageType(builder, route, typeof(IMessage), "a query");
            if (!QueryTypes.TryGetResultType(queryType, out _))
            {
                throw new InvalidOperationException($"{route.PathOf("MessageType")} names {queryType.FullName}, which isn't a query.");
            }

            options.QueryRoutes.Add(new ServiceBusQueryRoute(queryType, route.GetRequiredSetting("Queue")));
        }

        foreach (var route in section.GetEntries("Receive"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue", "Topic", "Subscription", "RequireHandler", "RecoveryEndpoint", "ImportDeadLetters", "Endpoint", "UseSessions");
            var messageType = GetMessageType(builder, route, typeof(IMessage), "a command, an event or a query");
            if (!ReceivableMessages.IsReceivable(messageType))
            {
                throw new InvalidOperationException($"{route.PathOf("MessageType")} names {messageType.FullName}, which isn't a command, an event or a query, so it can't be received.");
            }

            var queue = route["Queue"];
            var topic = route["Topic"];
            var subscription = route["Subscription"];
            var requireHandler = route.GetOptionalFlag("RequireHandler");
            var endpoint = route.GetOptionalSetting("RecoveryEndpoint");
            var import = route.GetOptionalFlag("ImportDeadLetters");
            var endpointName = route.GetOptionalSetting("Endpoint");
            var sessions = route.GetOptionalFlag("UseSessions");
            if (!string.IsNullOrWhiteSpace(queue) && topic is null && subscription is null)
            {
                options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(messageType, queue!, null, requireHandler, endpoint, import, endpointName, sessions));
            }
            else if (QueryTypes.TryGetResultType(messageType, out _))
            {
                throw new InvalidOperationException($"{route.Path} receives {messageType.FullName}, a query. Specify a Queue and omit Topic and Subscription.");
            }
            else if (queue is null && !string.IsNullOrWhiteSpace(topic) && !string.IsNullOrWhiteSpace(subscription))
            {
                options.ReceiveRoutes.Add(new ServiceBusReceiveRoute(messageType, topic!, subscription, requireHandler, endpoint, import, endpointName, sessions));
            }
            else
            {
                throw new InvalidOperationException($"{route.Path} requires either a Queue alone or both a Topic and a Subscription.");
            }
        }
    }

    private static Type GetMessageType(Route66Builder builder, IConfigurationSection route, Type requiredKind, string kindName)
    {
        var messageType = builder.GetMessageType(route.GetRequiredSetting("MessageType"), route.PathOf("MessageType"));
        if (!requiredKind.IsAssignableFrom(messageType))
        {
            throw new InvalidOperationException($"{route.PathOf("MessageType")} names {messageType.FullName}, which isn't {kindName}.");
        }

        return messageType;
    }

    private static void AddRoutes(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
        ValidateSessionRoutes(builder, options);
        var serializer = options.Serializer;
        builder.Services.TryAddSingleton<ServiceBusClientCache>();
        builder.Services.TryAddSingleton<ServiceBusAdministrationClientFactory>();

        foreach (var commandRoute in options.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
            {
                var clients = serviceProvider.GetRequiredService<ServiceBusClientCache>();
                return new ServiceBusCommandTransport(
                    clients.CreateSender(options, commandRoute.QueueName, commandRoute.CommandType.Name),
                    serviceProvider.GetEnvelopeFactoryFor(commandRoute.CommandType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusCommandTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>(),
                    clients.GetGate(options, commandRoute.QueueName));
            });
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
            {
                ValidateSessionContracts(serviceProvider);
                var clients = serviceProvider.GetRequiredService<ServiceBusClientCache>();
                return new ServiceBusEventTransport(
                    clients.CreateSender(options, eventRoute.TopicName, eventRoute.EventType.Name),
                    serviceProvider.GetEnvelopeFactoryFor(eventRoute.EventType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusEventTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>(),
                    eventRoute.UseSessions,
                    clients.GetGate(options, eventRoute.TopicName));
            });
        }

        AddQueryRoutes(builder, options);
        AddReceiveLoops(builder, options);
    }

    // Every query route of one UseAzureServiceBus call shares the AnswerQueue, and its session.
    private static void AddQueryRoutes(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
        if (options.QueryRoutes.Count == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(options.AnswerQueue))
        {
            throw new InvalidOperationException(
                $"{options.QueryRoutes[0].QueryType.FullName} is sent as a query over Service Bus, which needs an AnswerQueue: the session-enabled queue its answers come back to.");
        }

        if (options.QueryTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"QueryTimeout is {options.QueryTimeout}; it must be positive.");
        }

        var serializer = options.Serializer;
        foreach (var queryRoute in options.QueryRoutes)
        {
            builder.AddQueryRoute(queryRoute.QueryType, serviceProvider =>
            {
                var clients = serviceProvider.GetRequiredService<ServiceBusClientCache>();
                var loggerFactory = serviceProvider.GetService<ILoggerFactory>();
                var metrics = serviceProvider.GetRequiredService<Route66Metrics>();

                return new ServiceBusQueryTransport(
                    clients.CreateSender(options, queryRoute.QueueName, queryRoute.QueryType.Name),
                    clients.GetAnswerReceiver(options, options.AnswerQueue!, loggerFactory, metrics),
                    serviceProvider.GetEnvelopeFactoryFor(queryRoute.QueryType),
                    serializer,
                    options.QueryTimeout,
                    loggerFactory?.CreateLogger<ServiceBusQueryTransport>(),
                    metrics,
                    clients.GetGate(options, queryRoute.QueueName));
            });
        }
    }

    private sealed class SessionRoutes : Dictionary<((string Host, int Port) Broker, string Entity, Type? Event), bool> { }

    // Keep these registrations immutable. A later AddRoute66 may add an alias or a publisher
    // without changing the routes and wire names visible to an already-built provider.
    private sealed class SessionTopic
    {
        public SessionTopic((string Host, int Port) broker, string topic, Type contract, string? endpoint)
            => (Broker, Topic, Contract, Endpoint) = (broker, topic.ToUpperInvariant(), contract, endpoint);

        public (string Host, int Port) Broker { get; }
        public string Topic { get; }
        public Type Contract { get; }
        public string? Endpoint { get; }
    }

    private sealed class SessionContracts
    {
        public SessionContracts(IEnumerable<SessionTopic> routes, MessageEnvelopeFactory factory, IServiceProvider provider)
        {
            var names = factory.TypeNames;
            var publishers = routes.Where(r => r.Endpoint is null)
                .Select(r => (r.Broker, r.Topic, names.GetDeclaredName(r.Contract))).ToHashSet();
            foreach (var route in routes.Where(r => r.Endpoint is not null))
            {
                var endpoint = provider.GetEventEndpoint(route.Endpoint!);
                var accepted = endpoint.AcceptedNames(route.Contract, names.GetDeclaredName(route.Contract));
                if (accepted.Any(name => publishers.Contains((route.Broker, route.Topic, name))))
                    throw new InvalidOperationException($"Session endpoint '{route.Endpoint}' requires UseSessions on local publishers of its accepted wire names to the same topic.");
            }
        }
    }

    internal static void ValidateSessionContracts(IServiceProvider provider) => _ = provider.GetService<SessionContracts>();

    // Event processors accept any session. Never let them acquire a query reply session, even
    // if the answer queue was declared in a separate AddRoute66 call on the same namespace.
    private static void ValidateSessionRoutes(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
        if (GetReceiveEndpoint(options) is not { } broker) return;
        var routes = builder.Services.FirstOrDefault(s => s.ServiceType == typeof(SessionRoutes))?.ImplementationInstance as SessionRoutes;
        if (routes is null)
        {
            routes = new SessionRoutes();
            builder.Services.AddSingleton(routes);
        }
        void Register(string entity, bool eventSessions, Type? contract = null)
        {
            var key = (broker, entity.ToUpperInvariant(), contract);
            if (routes.TryGetValue(key, out var existing) && existing != eventSessions)
                throw new InvalidOperationException(contract is null
                    ? "Event sessions need a dedicated receiver distinct from command, query and answer queues."
                    : "A session subscription requires UseSessions on the local publisher of this event to the same topic.");
            routes[key] = eventSessions;
        }

        if (!string.IsNullOrWhiteSpace(options.AnswerQueue)) Register(options.AnswerQueue!, false);
        foreach (var command in options.CommandRoutes) Register(command.QueueName, false);
        foreach (var query in options.QueryRoutes) Register(query.QueueName, false);

        // A non-session subscription can accept either publisher. A session subscription
        // would dead-letter every matching message sent without a session ID.
        foreach (var publish in options.EventRoutes.Where(r => !r.UseSessions))
        {
            Register(publish.TopicName, false, publish.EventType);
            builder.Services.AddSingleton(new SessionTopic(broker, publish.TopicName, publish.EventType, null));
        }
        foreach (var route in options.ReceiveRoutes)
        {
            if (route.SubscriptionName is null) Register(route.QueueOrTopicName, route.UseSessions);
            else if (route.UseSessions)
            {
                Register(route.QueueOrTopicName, true, route.MessageType);
                if (route.EndpointName is not null)
                {
                    builder.Services.AddSingleton(new SessionTopic(broker, route.QueueOrTopicName, route.MessageType, route.EndpointName));
                    builder.Services.TryAddSingleton<SessionContracts>();
                }
            }
        }
    }

    // Shared across AddRoute66 calls. Competing processors with different type lists would reject each other's messages.
    private sealed class ReceiveEntities : HashSet<((string Host, int Port) Endpoint, string EntityPath)>
    {
    }

    private static (string Host, int Port)? GetReceiveEndpoint(Route66AzureServiceBusOptions options)
    {
        if (options.Namespace is not null) return (new Uri("sb://" + options.Namespace).IdnHost.ToUpperInvariant(), 5671);
        var connectionString = options.ConnectionString;
        Uri? endpoint;
        try
        {
            endpoint = ServiceBusConnectionStringProperties.Parse(connectionString).Endpoint;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            // As before, an invalid connection string fails when the client is resolved.
            return null;
        }

        if (endpoint is null)
        {
            return null;
        }

        // The SDK uses the namespace host over AMQPS. Only its emulator honors a custom port.
        // ServiceBusConnectionStringProperties does not expose the emulator flag publicly.
        var emulator = false;
        foreach (var setting in connectionString.Split(';'))
        {
            var separator = setting.IndexOf('=');
            if (separator > 0 && setting.Substring(0, separator).Trim().Equals("UseDevelopmentEmulator", StringComparison.OrdinalIgnoreCase)
                && bool.TryParse(setting.Substring(separator + 1), out var enabled))
            {
                emulator = enabled;
            }
        }

        var port = emulator ? (endpoint.Port < 0 ? 5672 : endpoint.Port) : 5671;
        return (endpoint.IdnHost.ToUpperInvariant(), port);
    }

    // One receive loop per queue or subscription, started and stopped with the host.
    private static void AddReceiveLoops(Route66Builder builder, Route66AzureServiceBusOptions options)
    {
        if (options.ReceiveRoutes.Count == 0)
        {
            return;
        }

        foreach (var commandType in options.ReceiveRoutes.Select(route => route.MessageType).Where(typeof(ICommand).IsAssignableFrom).Distinct())
        {
            builder.RequireCommandHandler(commandType);
        }

        foreach (var queryType in options.ReceiveRoutes.Select(route => route.MessageType).Distinct())
        {
            if (QueryTypes.TryGetResultType(queryType, out var resultType))
            {
                builder.RequireQueryHandler(queryType, resultType);
            }
        }

        var registered = builder.Services.FirstOrDefault(service => service.ServiceType == typeof(ReceiveEntities))?.ImplementationInstance as ReceiveEntities;
        if (registered is null)
        {
            registered = new ReceiveEntities();
            builder.Services.AddSingleton(registered);
        }

        var endpoint = GetReceiveEndpoint(options);
        var serializer = options.Serializer;
        var maxConcurrentMessages = options.MaxConcurrentMessages;
        // Service Bus entity names are case-insensitive. Keep the original spelling for the SDK and diagnostics.
        foreach (var entity in options.ReceiveRoutes.GroupBy(route =>
                     (QueueOrTopic: route.QueueOrTopicName.ToUpperInvariant(), Subscription: route.SubscriptionName?.ToUpperInvariant())))
        {
            var first = entity.First();
            // The SDK also accepts a subscription path in its single-argument overload.
            var entityPath = entity.Key.Subscription is null
                ? entity.Key.QueueOrTopic
                : $"{entity.Key.QueueOrTopic}/SUBSCRIPTIONS/{entity.Key.Subscription}";
            if (endpoint is { } address && !registered.Add((address, entityPath)))
            {
                var source = first.SubscriptionName is null
                    ? $"queue '{first.QueueOrTopicName}'"
                    : $"subscription '{first.SubscriptionName}' on topic '{first.QueueOrTopicName}'";
                throw new InvalidOperationException(
                    $"Service Bus {source} already has a receiver in this namespace. Configure all its receive routes in one UseAzureServiceBus call.");
            }

            var messageTypes = entity.Select(route => route.MessageType).Distinct().ToList();
            var name = first.EndpointName;
            if ((name is not null || first.UseSessions) && (endpoint is null || entityPath.EndsWith("/$DEADLETTERQUEUE", StringComparison.Ordinal)))
                throw new InvalidOperationException("A named or session receiver needs a valid namespace and source queue or subscription.");
            if (entity.Any(route => route.EndpointName != name || route.UseSessions != first.UseSessions))
                throw new InvalidOperationException("All routes on one receiver must use the same Endpoint and UseSessions setting.");
            if (name is not null)
            {
                if (entity.Any(route => route.RecoveryEndpoint is not null && route.RecoveryEndpoint != name))
                    throw new InvalidOperationException("DurableRetry must use the same logical ID as Endpoint.");
                builder.RegisterEndpoint(name, messageTypes);
            }
            if (first.UseSessions)
            {
                foreach (var type in messageTypes) ReceivableMessages.EnsureEvent(type);
            }

            var required = Route66HandlerRegistration.RequiredEvents(entity.Select(route => (route.MessageType, route.RequireHandler)));
            ReceivedMessageProcessor Processor(IServiceProvider sp) => new(
                sp.GetMessageTypesByName(messageTypes),
                serializer,
                sp.GetRequiredService<HandlerRunner>(),
                sp.GetService<IHandledMessageStore>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ReceivedMessageProcessor>(),
                sp.GetRequiredService<Route66Metrics>(),
                sp.GetRequiredService<MessageEnvelopeFactory>(),
                required,
                name is null ? null : sp.GetEventEndpoint(name))
            { Replies = options.Replies };

            var durable = entity.FirstOrDefault(route => route.RecoveryEndpoint is not null);
            BrokerEndpoint Endpoint(IServiceProvider sp) => sp.GetServices<BrokerEndpoint>()
                .Single(item => item.Id == durable!.RecoveryEndpoint);
            if (entity.Any(route => route.ImportDeadLetters && route.RecoveryEndpoint is null))
            {
                throw new InvalidOperationException("Dead-letter import requires a RecoveryEndpoint.");
            }
            if (durable is not null)
            {
                foreach (var route in entity)
                {
                    if (QueryTypes.TryGetResultType(route.MessageType, out _))
                    {
                        if (route.RecoveryEndpoint is not null)
                        {
                            throw new InvalidOperationException("DurableRetry applies only to commands and events.");
                        }
                        continue;
                    }
                    if (route.RecoveryEndpoint != durable.RecoveryEndpoint || route.ImportDeadLetters != durable.ImportDeadLetters)
                    {
                        throw new InvalidOperationException("Use the same recovery settings for every command and event on this receiver.");
                    }
                }

                if (endpoint is not { } broker || string.IsNullOrWhiteSpace(entity.Key.QueueOrTopic) ||
                    entity.Key.QueueOrTopic.EndsWith("/$DEADLETTERQUEUE", StringComparison.Ordinal) ||
                    entity.Key.Subscription?.EndsWith("/$DEADLETTERQUEUE", StringComparison.Ordinal) == true ||
                    (entity.Key.Subscription is not null && string.IsNullOrWhiteSpace(entity.Key.Subscription)))
                {
                    throw new InvalidOperationException("DurableRetry requires a valid namespace and queue or subscription.");
                }
                var binding = DeliveryIdentity.ConsumerKey(FormattableString.Invariant(
                    $"servicebus:v1:{broker.Host.Length}:{broker.Host}:{broker.Port}:{entity.Key.QueueOrTopic.Length}:{entity.Key.QueueOrTopic}:{entity.Key.Subscription}"));
                if (name is null) builder.RegisterEndpointId(durable.RecoveryEndpoint!);
                builder.Services.AddSingleton(sp => new BrokerEndpoint(durable.RecoveryEndpoint!, binding, Processor(sp)));
                if (durable.ImportDeadLetters)
                {
                    if (!registered.Add((broker, entityPath + "/$DEADLETTERQUEUE")))
                    {
                        throw new InvalidOperationException("The dead-letter source already has a receiver.");
                    }
                    builder.Services.AddSingleton(sp => new ServiceBusDeadLetterImporter(
                        sp.GetRequiredService<ServiceBusClientCache>().GetClient(options),
                        first.QueueOrTopicName, first.SubscriptionName, Endpoint(sp), sp.GetRequiredService<IBrokerRecovery>(),
                        sp.GetRequiredService<Route66Metrics>(), first.UseSessions));
                    builder.Services.AddSingleton<IDeadLetterImporter>(sp => sp.GetServices<ServiceBusDeadLetterImporter>()
                        .Single(importer => importer.EndpointId == durable.RecoveryEndpoint));
                }
            }

            var path = first.SubscriptionName is null ? first.QueueOrTopicName :
                $"{first.QueueOrTopicName}/Subscriptions/{first.SubscriptionName}";
            builder.Services.AddRoute66Receiver(name ?? durable?.RecoveryEndpoint, path, sp =>
            {
                ValidateSessionContracts(sp);
                var clients = sp.GetRequiredService<ServiceBusClientCache>();
                var logger = sp.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusReceiveLoop>() ?? NullLogger<ServiceBusReceiveLoop>.Instance;
                var metrics = sp.GetRequiredService<Route66Metrics>();
                var clock = sp.GetService<TimeProvider>() ?? TimeProvider.System;
                var selected = durable is null ? null : Endpoint(sp);
                var handoff = selected is null ? null : sp.GetRequiredService<IBrokerRecovery>();
                if (first.UseSessions)
                {
                    var sessions = clients.CreateEventSessionProcessor(options, first.QueueOrTopicName,
                        first.SubscriptionName, maxConcurrentMessages);
                    return new ServiceBusReceiveLoop(sessions, selected?.Processor ?? Processor(sp), selected, handoff,
                        logger, metrics, clock);
                }
                var processor = clients.CreateProcessor(options, first.QueueOrTopicName, first.SubscriptionName, maxConcurrentMessages);
                ServiceBusSender Answer(string queueName) => clients.GetAnswerSender(options, queueName);
                return selected is null
                    ? new ServiceBusReceiveLoop(processor, Processor(sp), logger, metrics, Answer, clock)
                    : new ServiceBusReceiveLoop(processor, selected, handoff!, logger, metrics, Answer, clock);
            });
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ServiceBusReceiveHostedService>());
    }
}
