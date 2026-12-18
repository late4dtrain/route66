using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.DependencyInjection;

public static class RabbitMqRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseRabbitMq reads when it isn't given a connection string.
    public const string ConfigurationSection = "RabbitMq";

    // Returns a builder for what else to do with the broker, such as EnsureCreated().
    public static Route66RabbitMqBuilder UseRabbitMq(this Route66Builder builder, string connectionString, Action<Route66RabbitMqOptions> configureOptions)
        => Register(builder, new Route66RabbitMqOptions { ConnectionString = connectionString }, configureOptions);

    /// <summary>The application owns this configured factory and must keep it unchanged. Route66 owns its connections.</summary>
    public static Route66RabbitMqBuilder UseRabbitMq(this Route66Builder builder, ConnectionFactory factory, Action<Route66RabbitMqOptions> configureOptions)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        if (string.IsNullOrWhiteSpace(factory.HostName) || string.IsNullOrEmpty(factory.VirtualHost))
            throw new ArgumentException("The RabbitMQ factory needs a broker and virtual host.", nameof(factory));
        return Register(builder, new Route66RabbitMqOptions { Factory = factory }, configureOptions);
    }

    private static Route66RabbitMqBuilder Register(Route66Builder builder, Route66RabbitMqOptions options, Action<Route66RabbitMqOptions> configureOptions)
    {
        configureOptions(options);
        options = options.Snapshot();
        builder.WhenRegisteringHandlers(() => Route66HandlerRegistration.RegisterAll(builder.Services, options.HandlerRegistrations));
        AddRoutes(builder, options);

        return new Route66RabbitMqBuilder(builder.Services, options);
    }

    // Reads the connection string, settings and routes from the RabbitMq section of the configuration given to
    // AddRoute66, e.g. Route66:RabbitMq. configureOptions can add to them in code.
    public static Route66RabbitMqBuilder UseRabbitMq(this Route66Builder builder, Action<Route66RabbitMqOptions>? configureOptions = null)
    {
        var section = builder.Configuration?.GetSection(ConfigurationSection) ?? throw new InvalidOperationException(
            "UseRabbitMq without a connection string reads its settings from configuration, but AddRoute66 wasn't given any. " +
            "Call AddRoute66(configuration.GetSection(\"Route66\"), …), or pass UseRabbitMq a connection string.");

        return builder.UseRabbitMq(section, configureOptions);
    }

    // The same, from any section: for a second broker, say. The section holds:
    // - ConnectionString (required), MaxConcurrentMessages, PrefetchCount, PublisherPool, Capacity, QueryTimeout, QueryLimits, StrictReplies and EnsureCreated;
    // - Send: entries of MessageType and Queue;
    // - Publish: entries of MessageType, Exchange and optional RoutingKey and RequireRoute;
    // - Query: entries of MessageType and Queue;
    // - Receive: entries of MessageType, Queue, RequireHandler and BoundTo, a list of Exchange and BindingKey (optional, "#") for EnsureCreated.
    // MessageType is the message's CloudEvents type name; see Route66Builder.GetMessageType.
    public static Route66RabbitMqBuilder UseRabbitMq(this Route66Builder builder, IConfiguration section, Action<Route66RabbitMqOptions>? configureOptions = null)
    {
        section.EnsureOnlyKnownSettings("ConnectionString", "MaxConcurrentMessages", "PrefetchCount", "PublisherPool", "Capacity",
            "QueryTimeout", "QueryLimits", "StrictReplies", "EnsureCreated", "Send", "Publish", "Query", "Receive");
        var options = new Route66RabbitMqOptions
        {
            ConnectionString = section.GetRequiredSetting("ConnectionString"),
            Capacity = section.GetBrokerCapacity(),
            StrictReplies = RabbitMqReplyOptions.Read(section),
            QueryLimits = section.GetBrokerQueryLimits()
        };

        if (section.GetChildren().FirstOrDefault(child => child.Key.Equals("PublisherPool", StringComparison.OrdinalIgnoreCase)) is { } pool)
        {
            if (pool.Value is not null || !pool.GetChildren().Any())
                throw new InvalidOperationException($"{pool.Path} must contain named settings.");
            pool.EnsureOnlyKnownSettings("Size", "IdleTimeout", "RentalTimeout", "ShutdownTimeout");
            foreach (var child in pool.GetChildren()) pool.GetOptionalSetting(child.Key);
            pool.Bind(options.PublisherPool);
        }

        if (section.GetOptionalSetting("PrefetchCount") is not null)
        {
            options.PrefetchCount = section.GetValue<ushort>("PrefetchCount");
        }

        if (section.GetOptionalSetting("MaxConcurrentMessages") is not null)
        {
            options.MaxConcurrentMessages = section.GetValue<ushort>("MaxConcurrentMessages");
        }

        if (section.GetValue<TimeSpan?>("QueryTimeout") is { } queryTimeout)
        {
            options.QueryTimeout = queryTimeout;
        }

        // A callback may narrow configured permissions, including by editing the original array.
        var configuredQueues = options.StrictReplies?.Queues.ToArray();
        var directReplyTo = options.StrictReplies?.DirectReplyTo == true;
        configureOptions?.Invoke(options);
        if (configuredQueues is not null && (options.StrictReplies?.Queues is not { } queues ||
            options.StrictReplies.DirectReplyTo && !directReplyTo ||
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

        var rabbitMq = new Route66RabbitMqBuilder(builder.Services, options);
        if (section.GetValue<bool>("EnsureCreated"))
        {
            rabbitMq.EnsureCreated();
        }

        return rabbitMq;
    }

    private static void AddConfiguredRoutes(Route66Builder builder, IConfiguration section, Route66RabbitMqOptions options)
    {
        foreach (var route in section.GetEntries("Send"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue");
            var commandType = GetMessageType(builder, route, typeof(ICommand), "a command");
            options.CommandRoutes.Add(new RabbitMqCommandRoute(commandType, route.GetRequiredSetting("Queue")));
        }

        foreach (var route in section.GetEntries("Publish"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Exchange", "RoutingKey", "RequireRoute");
            var eventType = GetMessageType(builder, route, typeof(IEvent), "an event");
            options.EventRoutes.Add(new RabbitMqEventRoute(eventType, route.GetRequiredSetting("Exchange"),
                route["RoutingKey"] ?? string.Empty, route.GetOptionalFlag("RequireRoute")));
        }

        foreach (var route in section.GetEntries("Query"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue");
            var queryType = GetMessageType(builder, route, typeof(IMessage), "a query");
            if (!QueryTypes.TryGetResultType(queryType, out _))
            {
                throw new InvalidOperationException($"{route.PathOf("MessageType")} names {queryType.FullName}, which isn't a query.");
            }

            options.QueryRoutes.Add(new RabbitMqQueryRoute(queryType, route.GetRequiredSetting("Queue")));
        }

        foreach (var route in section.GetEntries("Receive"))
        {
            route.EnsureOnlyKnownSettings("MessageType", "Queue", "BoundTo", "RequireHandler", "RecoveryEndpoint", "DeadLetterQueue", "Endpoint");
            var messageType = GetMessageType(builder, route, typeof(IMessage), "a command, an event or a query");
            if (!ReceivableMessages.IsReceivable(messageType))
            {
                throw new InvalidOperationException($"{route.PathOf("MessageType")} names {messageType.FullName}, which isn't a command, an event or a query, so it can't be received.");
            }

            var receiveRoute = new RabbitMqReceiveRoute(messageType, route.GetRequiredSetting("Queue"), route.GetOptionalFlag("RequireHandler"),
                route.GetOptionalSetting("RecoveryEndpoint"), route.GetOptionalSetting("DeadLetterQueue"), route.GetOptionalSetting("Endpoint"));
            foreach (var binding in route.GetEntries("BoundTo"))
            {
                binding.EnsureOnlyKnownSettings("Exchange", "BindingKey");
                receiveRoute.Bindings.Add(new RabbitMqBinding(binding.GetRequiredSetting("Exchange"), binding["BindingKey"] ?? "#"));
            }

            options.ReceiveRoutes.Add(receiveRoute);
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

    private static void AddRoutes(Route66Builder builder, Route66RabbitMqOptions options)
    {
        if (options.MaxConcurrentMessages == 0)
        {
            throw new InvalidOperationException("MaxConcurrentMessages must be at least 1.");
        }

        var serializer = options.Serializer;
        builder.Services.TryAddSingleton<RabbitMqConnectionCache>();

        foreach (var commandRoute in options.CommandRoutes)
        {
            builder.AddCommandRoute(commandRoute.CommandType, serviceProvider =>
                new RabbitMqCommandTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(options),
                    commandRoute.QueueName,
                    serviceProvider.GetEnvelopeFactoryFor(commandRoute.CommandType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqCommandTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>())
                { Gate = serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetGate(options, string.Empty, commandRoute.QueueName) });
        }

        foreach (var eventRoute in options.EventRoutes)
        {
            builder.AddEventRoute(eventRoute.EventType, serviceProvider =>
                new RabbitMqEventTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(options),
                    eventRoute.ExchangeName,
                    eventRoute.RoutingKey,
                    serviceProvider.GetEnvelopeFactoryFor(eventRoute.EventType),
                    serializer,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqEventTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>(),
                    eventRoute.RequireRoute)
                { Gate = serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetGate(options, eventRoute.ExchangeName, eventRoute.RoutingKey) });
        }

        if (options.QueryRoutes.Count > 0 && options.QueryTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"QueryTimeout is {options.QueryTimeout}; it must be positive.");
        }

        foreach (var queryRoute in options.QueryRoutes)
        {
            builder.AddQueryRoute(queryRoute.QueryType, serviceProvider =>
                new RabbitMqQueryTransport(
                    serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetQueryChannel(
                        options,
                        serviceProvider.GetService<ILoggerFactory>(),
                        serviceProvider.GetRequiredService<Route66Metrics>()),
                    queryRoute.QueueName,
                    serviceProvider.GetEnvelopeFactoryFor(queryRoute.QueryType),
                    serializer,
                    options.QueryTimeout,
                    serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqQueryTransport>(),
                    serviceProvider.GetRequiredService<Route66Metrics>())
                { Gate = serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetGate(options, string.Empty, queryRoute.QueueName) });
        }

        AddReceiveLoops(builder, options);
    }

    // Shared across AddRoute66 calls. Competing consumers with different type lists would reject each other's messages.
    private sealed class ReceiveQueues : HashSet<((string Host, int Port, string VirtualHost) Endpoint, string QueueName)>
    {
    }

    private sealed class ImportRoute
    {
        public ImportRoute((string Host, int Port, string VirtualHost) broker, string queue, string deadLetters)
        {
            Broker = broker;
            Queue = queue;
            DeadLetters = deadLetters;
        }

        public (string Host, int Port, string VirtualHost) Broker { get; }
        public string Queue { get; }
        public string DeadLetters { get; }
    }

    // A sender can declare the queue before its receiver, including across separate UseRabbitMq calls.
    internal static IReadOnlyDictionary<string, string> GetDeadLetterQueues(IServiceProvider services, Route66RabbitMqOptions options)
    {
        var endpoint = GetReceiveEndpoint(options);
        return services.GetServices<ImportRoute>().Where(route => route.Broker == endpoint)
            .ToDictionary(route => route.Queue, route => route.DeadLetters);
    }

    private static (string Host, int Port, string VirtualHost)? GetReceiveEndpoint(Route66RabbitMqOptions options)
    {
        if (options.FactoryEndpoint is { } endpoint) return endpoint;
        try
        {
            // Use the client's default port and decoded virtual host, independent of the credentials.
            return Route66RabbitMqOptions.EndpointOf(new ConnectionFactory { Uri = new Uri(options.ConnectionString) });
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            // As before, an invalid connection string fails when the connection is resolved.
            return null;
        }
    }

    // One receive loop per queue, started and stopped with the host.
    private static void AddReceiveLoops(Route66Builder builder, Route66RabbitMqOptions options)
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

        var registered = builder.Services.FirstOrDefault(service => service.ServiceType == typeof(ReceiveQueues))?.ImplementationInstance as ReceiveQueues;
        if (registered is null)
        {
            registered = new ReceiveQueues();
            builder.Services.AddSingleton(registered);
        }

        var endpoint = GetReceiveEndpoint(options);
        var serializer = options.Serializer;
        var maxConcurrentMessages = options.MaxConcurrentMessages;
        foreach (var queue in options.ReceiveRoutes.GroupBy(route => route.QueueName))
        {
            if (endpoint is { } address && !registered.Add((address, queue.Key)))
            {
                throw new InvalidOperationException(
                    $"RabbitMQ queue '{queue.Key}' already has a receiver on this broker and virtual host. Configure all its receive routes in one UseRabbitMq call.");
            }

            var messageTypes = queue.Select(route => route.MessageType).Distinct().ToList();
            var name = queue.First().EndpointName;
            if (queue.Any(route => route.EndpointName != name))
                throw new InvalidOperationException("All routes on one receiver must use the same Endpoint setting.");
            if (name is not null)
            {
                if (endpoint is null || string.IsNullOrWhiteSpace(queue.Key))
                    throw new InvalidOperationException("A named receiver needs a valid broker and queue.");
                if (queue.Any(route => route.RecoveryEndpoint is not null && route.RecoveryEndpoint != name))
                    throw new InvalidOperationException("DurableRetry must use the same logical ID as Endpoint.");
                builder.RegisterEndpoint(name, messageTypes);
            }

            var required = Route66HandlerRegistration.RequiredEvents(queue.Select(route => (route.MessageType, route.RequireHandler)));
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

            var durable = queue.FirstOrDefault(route => route.RecoveryEndpoint is not null);
            BrokerEndpoint Endpoint(IServiceProvider sp) => sp.GetServices<BrokerEndpoint>()
                .Single(item => item.Id == durable!.RecoveryEndpoint);
            if (queue.Any(route => route.DeadLetterQueue is not null && route.RecoveryEndpoint is null))
            {
                throw new InvalidOperationException("Dead-letter import requires a RecoveryEndpoint.");
            }
            if (durable is not null)
            {
                foreach (var route in queue)
                {
                    if (QueryTypes.TryGetResultType(route.MessageType, out _))
                    {
                        if (route.RecoveryEndpoint is not null)
                        {
                            throw new InvalidOperationException("DurableRetry applies only to commands and events.");
                        }
                        continue;
                    }
                    if (route.RecoveryEndpoint != durable.RecoveryEndpoint || route.DeadLetterQueue != durable.DeadLetterQueue)
                    {
                        throw new InvalidOperationException("Use the same recovery settings for every command and event on this receiver.");
                    }
                }

                if (endpoint is not { } broker || string.IsNullOrWhiteSpace(queue.Key))
                {
                    throw new InvalidOperationException("DurableRetry requires a valid broker and a named queue.");
                }
                var binding = DeliveryIdentity.ConsumerKey(FormattableString.Invariant(
                    $"rabbitmq:v1:{broker.Host.Length}:{broker.Host}:{broker.Port}:{broker.VirtualHost.Length}:{broker.VirtualHost}:{queue.Key}"));
                if (name is null) builder.RegisterEndpointId(durable.RecoveryEndpoint!);
                builder.Services.AddSingleton(sp => new BrokerEndpoint(durable.RecoveryEndpoint!, binding, Processor(sp)));
                if (durable.DeadLetterQueue is { } deadLetters)
                {
                    // An import source cannot also be a consumer or feed another endpoint, even across AddRoute66 calls.
                    if (string.IsNullOrWhiteSpace(deadLetters) || !registered.Add((broker, deadLetters)))
                    {
                        throw new InvalidOperationException("Specify a dedicated dead-letter queue distinct from every receive queue.");
                    }
                    builder.Services.AddSingleton(new ImportRoute(broker, queue.Key, deadLetters));
                    builder.Services.AddSingleton(sp => new RabbitMqDeadLetterImporter(
                        sp.GetRequiredService<RabbitMqConnectionCache>().GetReceivingConnection(options),
                        queue.Key, deadLetters, Endpoint(sp), sp.GetRequiredService<IBrokerRecovery>(), sp.GetRequiredService<Route66Metrics>()));
                    builder.Services.AddSingleton<IDeadLetterImporter>(sp => sp.GetServices<RabbitMqDeadLetterImporter>()
                        .Single(importer => importer.EndpointId == durable.RecoveryEndpoint));
                }
            }

            builder.Services.AddRoute66Receiver(name ?? durable?.RecoveryEndpoint, queue.Key, sp =>
            {
                var clients = sp.GetRequiredService<RabbitMqConnectionCache>();
                var logger = sp.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqReceiveLoop>() ?? NullLogger<RabbitMqReceiveLoop>.Instance;
                var metrics = sp.GetRequiredService<Route66Metrics>();
                var clock = sp.GetService<TimeProvider>() ?? TimeProvider.System;
                var connection = clients.GetReceivingConnection(options);
                var answers = clients.GetConnection(options);
                return durable is null
                    ? new RabbitMqReceiveLoop(connection, queue.Key, maxConcurrentMessages, Processor(sp), logger, metrics, answers, clock,
                        options.PrefetchCount)
                    : new RabbitMqReceiveLoop(connection, queue.Key, maxConcurrentMessages, Endpoint(sp),
                        sp.GetRequiredService<IBrokerRecovery>(), logger, metrics, answers, clock, options.PrefetchCount);
            });
        }

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RabbitMqReceiveHostedService>());
    }
}
