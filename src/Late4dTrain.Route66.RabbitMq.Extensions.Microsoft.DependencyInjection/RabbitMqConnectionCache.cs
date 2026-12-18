using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.DependencyInjection;

// Explicit query limits own their own reply channel while plain registrations keep sharing.
internal class RabbitMqConnectionCache : IAsyncDisposable, IDisposable
{
    private readonly Dictionary<(object Client, bool Receiving), RabbitMqConnection> _connections = new();
    private readonly Dictionary<object, RabbitMqQueryChannel> _queryChannels = new();
    private readonly Dictionary<(object Client, string Exchange, string Key), DestinationGate> _gates = new();
    private readonly Route66Metrics _metrics;
    private readonly TimeProvider _clock;
    private volatile bool _disposed;

    public RabbitMqConnectionCache(Route66Metrics? metrics = null, TimeProvider? clock = null)
    {
        _metrics = metrics ?? Route66Metrics.Shared;
        _clock = clock ?? TimeProvider.System;
    }

    public DestinationGate? GetGate(Route66RabbitMqOptions registration, string exchange, string key)
    {
        if (registration.Capacity is null) return null;
        lock (_gates)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RabbitMqConnectionCache));
            var address = (registration.ClientKey, exchange, key);
            if (!_gates.TryGetValue(address, out var gate))
            {
                gate = new DestinationGate(RabbitMqTelemetry.MessagingSystem, RabbitMqTelemetry.PublishDestination(exchange, key),
                    registration.Capacity, _metrics, _clock);
                _gates.Add(address, gate);
            }
            return gate;
        }
    }

    public RabbitMqConnection GetConnection(Route66RabbitMqOptions registration)
    {
        return GetConnection(registration, receiving: false);
    }

    // A separate connection for consuming, as RabbitMQ recommends: flow control that blocks a publishing connection
    // then can't hold up consumers too.
    public RabbitMqConnection GetReceivingConnection(Route66RabbitMqOptions registration)
    {
        return GetConnection(registration, receiving: true);
    }

    // On the publishing connection: the answers come back to the channel that published the queries.
    public RabbitMqQueryChannel GetQueryChannel(Route66RabbitMqOptions registration, ILoggerFactory? loggerFactory, Route66Metrics metrics)
    {
        var connection = GetConnection(registration);
        lock (_queryChannels)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RabbitMqConnectionCache));
            var key = registration.QueryLimits is null ? registration.ClientKey : registration;
            if (!_queryChannels.TryGetValue(key, out var queryChannel))
            {
                queryChannel = new RabbitMqQueryChannel(
                    connection,
                    new PendingQueries(loggerFactory?.CreateLogger<PendingQueries>(), metrics, registration.QueryLimits, _clock),
                    loggerFactory?.CreateLogger<RabbitMqQueryChannel>());
                _queryChannels.Add(key, queryChannel);
            }

            return queryChannel;
        }
    }

    private RabbitMqConnection GetConnection(Route66RabbitMqOptions registration, bool receiving)
    {
        lock (_connections)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RabbitMqConnectionCache));
            if (!_connections.TryGetValue((registration.ClientKey, receiving), out var connection))
            {
                var pool = receiving ? null : registration.PublisherPool;
                if (registration.Factory is { } configured)
                {
                    void ValidateEndpoint()
                    {
                        if (Route66RabbitMqOptions.EndpointOf(configured) != registration.FactoryEndpoint)
                            throw new InvalidOperationException("The RabbitMQ factory changed its broker or virtual host after registration.");
                    }
                    ValidateEndpoint();
                    connection = new RabbitMqConnection(configured, ValidateEndpoint, configured.AutomaticRecoveryEnabled, pool, _clock, _metrics);
                }
                else
                {
                    connection = new RabbitMqConnection(new ConnectionFactory
                    {
                        Uri = new Uri(registration.ConnectionString),
                        ClientProvidedName = receiving ? "Route66 (receiving)" : "Route66"
                    }, publisherPool: pool, clock: _clock, metrics: _metrics);
                }
                _connections.Add((registration.ClientKey, receiving), connection);
            }

            return connection;
        }
    }

    public async ValueTask DisposeAsync()
    {
        DestinationGate[] gates;
        lock (_gates)
        {
            _disposed = true;
            gates = new DestinationGate[_gates.Count];
            _gates.Values.CopyTo(gates, 0);
            _gates.Clear();
        }
        foreach (var gate in gates) gate.Dispose();

        RabbitMqQueryChannel[] queryChannels;
        lock (_queryChannels)
        {
            queryChannels = new RabbitMqQueryChannel[_queryChannels.Count];
            _queryChannels.Values.CopyTo(queryChannels, 0);
            _queryChannels.Clear();
        }

        try
        {
            // Start every independent shutdown budget before awaiting any one query channel.
            await Task.WhenAll(Array.ConvertAll(queryChannels, channel => channel.DisposeAsync().AsTask())).ConfigureAwait(false);
        }
        finally
        {
            RabbitMqConnection[] connections;
            lock (_connections)
            {
                connections = new RabbitMqConnection[_connections.Count];
                _connections.Values.CopyTo(connections, 0);
                _connections.Clear();
            }

            foreach (var connection in connections)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
