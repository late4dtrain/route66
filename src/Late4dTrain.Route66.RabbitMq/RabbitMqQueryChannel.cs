using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Late4dTrain.Route66.RabbitMq;

// The channel an application sends its queries on and gets their answers back on, through RabbitMQ's direct reply-to:
// it consumes the pseudo-queue amq.rabbitmq.reply-to, and each query published on the same channel names that as its
// reply_to, so the broker hands the answer straight back to this channel. There is no queue to create for answers, and
// nothing is left behind when the application stops. Opened on the first query, and again after the channel closes;
// queries waiting on a channel that closed time out. One per connection, shared by every query route on it.
public class RabbitMqQueryChannel : IAsyncDisposable
{
    public const string DirectReplyTo = "amq.rabbitmq.reply-to";

    private static readonly CreateChannelOptions ChannelOptions = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    private readonly RabbitMqConnection _connection;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _channelLock = new(1, 1);
    private IChannel? _channel;

    public RabbitMqQueryChannel(RabbitMqConnection connection, PendingQueries pending, ILogger? logger = null)
    {
        _connection = connection;
        Pending = pending;
        _logger = logger ?? NullLogger.Instance;
    }

    public PendingQueries Pending { get; }

    // Through the default exchange to queueName, mandatory: a query that no queue receives fails here, at once. Publishes
    // one at a time, because a channel isn't safe to publish on from several threads.
    public async Task PublishAsync(string queueName, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        properties.ReplyTo = DirectReplyTo;

        await _channelLock.WaitAsync(cancellationToken);
        try
        {
            var channel = await GetChannelAsync(cancellationToken);
            await channel.BasicPublishAsync(string.Empty, queueName, true, properties, body, cancellationToken);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _channelLock.WaitAsync();
        try
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync();
                _channel = null;
            }
        }
        finally
        {
            _channelLock.Release();
        }
    }

    // Answers arrive without acknowledgements, as direct reply-to requires. The body is copied, because the client reuses
    // its memory once this returns, and the query reads it later.
    internal void HandleAnswer(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body)
    {
        var answer = RabbitMqMessageReader.TryRead(properties, body.ToArray(), out var unreadableReason);
        if (answer is null)
        {
            RabbitMqLog.UnreadableAnswer(_logger, properties.MessageId, unreadableReason);
            return;
        }

        Pending.TryAnswer(answer);
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        if (_channel is not null)
        {
            await _channel.DisposeAsync();
            _channel = null;
        }

        var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken);
        try
        {
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                HandleAnswer(delivery.BasicProperties, delivery.Body);
                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(DirectReplyTo, autoAck: true, consumer, cancellationToken);
            _channel = channel;
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }
}
