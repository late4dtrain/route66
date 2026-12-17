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
    private readonly Action? _validateEndpoint;
    private readonly bool _automaticRecoveryEnabled;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private IConnection? _connection;

    public RabbitMqConnection(ConnectionFactory connectionFactory)
        : this(connectionFactory, null, connectionFactory.AutomaticRecoveryEnabled)
    {
    }

    internal RabbitMqConnection(IConnectionFactory connectionFactory, Action? validateEndpoint = null, bool automaticRecoveryEnabled = true)
    {
        _connectionFactory = connectionFactory;
        _validateEndpoint = validateEndpoint;
        _automaticRecoveryEnabled = automaticRecoveryEnabled;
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
            if (_connection is { } connection)
            {
                _connection = null;
                try
                {
                    if (_automaticRecoveryEnabled || connection.IsOpen) await connection.CloseAsync();
                }
                finally
                {
                    await connection.DisposeAsync();
                }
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
        if (_connection is { } current && (_automaticRecoveryEnabled || current.IsOpen))
        {
            return current;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { } existing)
            {
                // Another caller may have replaced the connection while we waited. Never
                // compete with SDK recovery or retry an in-flight publish on a new connection.
                if (_automaticRecoveryEnabled || existing.IsOpen) return existing;
                _connection = null;
                await existing.DisposeAsync();
            }
            cancellationToken.ThrowIfCancellationRequested();
            _validateEndpoint?.Invoke();
            return _connection = await _connectionFactory.CreateConnectionAsync(cancellationToken);
        }
        finally
        {
            _connectionLock.Release();
        }
    }
}
