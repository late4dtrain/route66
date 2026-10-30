using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.DependencyInjection;

// One RabbitMqConnection (one AMQP connection, opened on first use) per connection string, owned by the container, and
// one query channel on it.
internal class RabbitMqConnectionCache : IAsyncDisposable, IDisposable
{
    private readonly Dictionary<(string ConnectionString, bool Receiving), RabbitMqConnection> _connections = new();
    private readonly Dictionary<string, RabbitMqQueryChannel> _queryChannels = new();

    public RabbitMqConnection GetConnection(string connectionString)
    {
        return GetConnection(connectionString, receiving: false);
    }

    // A separate connection for consuming, as RabbitMQ recommends: flow control that blocks a publishing connection
    // then can't hold up consumers too.
    public RabbitMqConnection GetReceivingConnection(string connectionString)
    {
        return GetConnection(connectionString, receiving: true);
    }

    // On the publishing connection: the answers come back to the channel that published the queries.
    public RabbitMqQueryChannel GetQueryChannel(string connectionString, ILoggerFactory? loggerFactory, Route66Metrics metrics)
    {
        var connection = GetConnection(connectionString);
        lock (_queryChannels)
        {
            if (!_queryChannels.TryGetValue(connectionString, out var queryChannel))
            {
                queryChannel = new RabbitMqQueryChannel(
                    connection,
                    new PendingQueries(loggerFactory?.CreateLogger<PendingQueries>(), metrics),
                    loggerFactory?.CreateLogger<RabbitMqQueryChannel>());
                _queryChannels.Add(connectionString, queryChannel);
            }

            return queryChannel;
        }
    }

    private RabbitMqConnection GetConnection(string connectionString, bool receiving)
    {
        lock (_connections)
        {
            if (!_connections.TryGetValue((connectionString, receiving), out var connection))
            {
                connection = new RabbitMqConnection(new ConnectionFactory
                {
                    Uri = new Uri(connectionString),
                    ClientProvidedName = receiving ? "Route66 (receiving)" : "Route66"
                });
                _connections.Add((connectionString, receiving), connection);
            }

            return connection;
        }
    }

    public async ValueTask DisposeAsync()
    {
        RabbitMqQueryChannel[] queryChannels;
        lock (_queryChannels)
        {
            queryChannels = new RabbitMqQueryChannel[_queryChannels.Count];
            _queryChannels.Values.CopyTo(queryChannels, 0);
            _queryChannels.Clear();
        }

        foreach (var queryChannel in queryChannels)
        {
            await queryChannel.DisposeAsync();
        }

        RabbitMqConnection[] connections;
        lock (_connections)
        {
            connections = new RabbitMqConnection[_connections.Count];
            _connections.Values.CopyTo(connections, 0);
            _connections.Clear();
        }

        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
