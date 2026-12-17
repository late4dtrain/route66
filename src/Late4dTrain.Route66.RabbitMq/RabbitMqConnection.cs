using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Diagnostics;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Late4dTrain.Route66.RabbitMq;

// Opens the connection on the first publish rather than at startup, so resolving the router never needs a reachable broker.
// Each publisher owns its confirmed channel exclusively until it receives a broker outcome.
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
    private readonly RabbitMqPublisherPool? _pool;
    private IConnection? _connection;
    private int _disposed;

    public RabbitMqConnection(ConnectionFactory connectionFactory)
        : this(connectionFactory, null, connectionFactory.AutomaticRecoveryEnabled)
    {
    }

    public RabbitMqConnection(ConnectionFactory connectionFactory, RabbitMqPublisherPoolOptions pool,
        TimeProvider? clock = null, Route66Metrics? metrics = null)
        : this(connectionFactory, null, connectionFactory.AutomaticRecoveryEnabled, pool, clock, metrics)
    {
    }

    internal RabbitMqConnection(IConnectionFactory connectionFactory, Action? validateEndpoint = null, bool automaticRecoveryEnabled = true,
        RabbitMqPublisherPoolOptions? publisherPool = null, TimeProvider? clock = null, Route66Metrics? metrics = null)
    {
        _connectionFactory = connectionFactory;
        _validateEndpoint = validateEndpoint;
        _automaticRecoveryEnabled = automaticRecoveryEnabled;
        if (publisherPool?.Snapshot() is { Size: > 0 } settings)
            _pool = new RabbitMqPublisherPool(settings, GetConnectionAsync, PublisherChannelOptions,
                clock ?? TimeProvider.System, metrics ?? Route66Metrics.Shared);
    }

    public Task PublishAsync(
        string exchangeName,
        string routingKey,
        bool mandatory,
        BasicProperties properties,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken = default)
    {
        return _pool is null
            ? PublishUnpooledAsync(exchangeName, routingKey, mandatory, properties, body, cancellationToken)
            : _pool.PublishAsync(exchangeName, routingKey, mandatory, properties, body, cancellationToken);
    }

    internal async Task PublishBatchAsync(Func<IChannel, IConnection, Action, Task> publish, CancellationToken token)
    {
        if (_pool is not null)
        {
            await _pool.PublishAsync((channel, owner, generation) =>
                publish(channel, owner, () => _pool.CheckGeneration(generation)), token);
            return;
        }

        // An unpooled batch also spans multiple confirmations. The SDK can recover
        // the same channel object, so IsOpen alone cannot fence an interrupted batch.
        var connection = await GetConnectionAsync(token);
        var interrupted = 0;
        Task OnShutdown(object sender, ShutdownEventArgs args)
        {
            Interlocked.Exchange(ref interrupted, 1);
            return Task.CompletedTask;
        }

        connection.ConnectionShutdownAsync += OnShutdown;
        try
        {
            await using var channel = await connection.CreateChannelAsync(PublisherChannelOptions, token);
            await publish(channel, connection, () =>
            {
                if (Volatile.Read(ref interrupted) != 0)
                    throw new IOException("The RabbitMQ publisher connection was interrupted.");
            });
        }
        finally
        {
            connection.ConnectionShutdownAsync -= OnShutdown;
        }
    }

    // A saturated publisher pool must not prevent a receiver from settling a query.
    internal async Task PublishUnpooledAsync(string exchange, string routingKey, bool mandatory, BasicProperties properties,
        ReadOnlyMemory<byte> body, CancellationToken token)
    {
        var connection = await GetConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(PublisherChannelOptions, token);
        await channel.BasicPublishAsync(exchange, routingKey, mandatory, properties, body, token);
    }

    // For receiving: a long-lived channel the caller owns and closes.
    public async Task<IChannel> CreateChannelAsync(CreateChannelOptions options, CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(cancellationToken);

        return await connection.CreateChannelAsync(options, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (_pool is not null) await _pool.DisposeAsync();
        }
        finally
        {
            await CloseConnectionAsync();
        }
    }

    // Closing the underlying AMQP connection allows a supervised receiver to reconnect.
    // Disposing the owner above is terminal and stops all future channel creation.
    internal async Task CloseConnectionAsync()
    {
        // Don't block shutdown on a connection attempt which has ignored cancellation. The
        // creator checks for disposal after publishing its reference and closes a late result.
        if (Interlocked.Exchange(ref _connection, null) is not { } connection) return;
        if (_pool is not null) connection.ConnectionShutdownAsync -= ConnectionShutdownAsync;
        try
        {
            if (_automaticRecoveryEnabled || connection.IsOpen) await connection.CloseAsync();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RabbitMqConnection));
        if (Volatile.Read(ref _connection) is { } current && (_automaticRecoveryEnabled || current.IsOpen))
        {
            return current;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RabbitMqConnection));
            if (Volatile.Read(ref _connection) is { } existing)
            {
                // Another caller may have replaced the connection while we waited. Never
                // compete with SDK recovery or retry an in-flight publish on a new connection.
                if (_automaticRecoveryEnabled || existing.IsOpen) return existing;
                if (Interlocked.Exchange(ref _connection, null) is null) throw new ObjectDisposedException(nameof(RabbitMqConnection));
                if (_pool is not null)
                {
                    existing.ConnectionShutdownAsync -= ConnectionShutdownAsync;
                    _pool.Invalidate();
                }
                await existing.DisposeAsync();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RabbitMqConnection));
            _validateEndpoint?.Invoke();
            var connection = await _connectionFactory.CreateConnectionAsync(cancellationToken);
            if (_pool is not null) connection.ConnectionShutdownAsync += ConnectionShutdownAsync;
            Volatile.Write(ref _connection, connection);
            if (Volatile.Read(ref _disposed) == 0) return connection;
            await CloseConnectionAsync();
            throw new ObjectDisposedException(nameof(RabbitMqConnection));
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private Task ConnectionShutdownAsync(object sender, ShutdownEventArgs args)
    {
        // SDK recovery can reopen the same connection and channel objects.
        _pool!.Invalidate();
        return Task.CompletedTask;
    }
}
