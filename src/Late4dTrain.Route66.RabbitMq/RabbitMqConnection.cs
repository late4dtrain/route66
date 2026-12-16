using System;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;

namespace Late4dTrain.Route66.RabbitMq;

// Opens the connection on the first publish rather than at startup, so resolving the router never needs a reachable broker.
// Channels aren't safe to share between threads, so every publish gets its own, with publisher confirms:
// PublishAsync completes once the broker has the message and throws if it is nacked or returned as unroutable.
public class RabbitMqConnection : IAsyncDisposable, IDisposable
{
    private static readonly CreateChannelOptions PublisherChannelOptions = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    private readonly IConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private IConnection? _connection;

    public RabbitMqConnection(ConnectionFactory connectionFactory)
        : this((IConnectionFactory)connectionFactory)
    {
    }

    internal RabbitMqConnection(IConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task PublishAsync(
        string exchangeName,
        string routingKey,
        bool mandatory,
        BasicProperties properties,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(PublisherChannelOptions, cancellationToken);

        await channel.BasicPublishAsync(exchangeName, routingKey, mandatory, properties, body, cancellationToken);
    }

    // For receiving: a long-lived channel the caller owns and closes.
    public async Task<IChannel> CreateChannelAsync(CreateChannelOptions options, CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(cancellationToken);

        return await connection.CreateChannelAsync(options, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            if (_connection is not null)
            {
                await _connection.CloseAsync();
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is not null)
        {
            return _connection;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            return _connection ??= await _connectionFactory.CreateConnectionAsync(cancellationToken);
        }
        finally
        {
            _connectionLock.Release();
        }
    }
}
