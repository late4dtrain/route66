using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Messaging;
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
// queries waiting on a channel that closed time out. One per connection by default, or per registration with explicit query limits.
public class RabbitMqQueryChannel : IAsyncDisposable
{
    public const string DirectReplyTo = "amq.rabbitmq.reply-to";

    private static readonly CreateChannelOptions ChannelOptions = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    private readonly RabbitMqConnection _connection;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _channelLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private volatile bool _stopped;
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
    public Task PublishAsync(string queueName, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) =>
        PublishCoreAsync(queueName, properties, body, null, cancellationToken);

    internal Task PublishAsync(string queueName, MessageEnvelope envelope, PendingQueries.Request request) =>
        PublishCoreAsync(queueName, null, envelope.Data, (envelope, request), request.Token);

    private async Task PublishCoreAsync(string queueName, BasicProperties? properties, ReadOnlyMemory<byte> body,
        (MessageEnvelope Envelope, PendingQueries.Request Request)? query, CancellationToken caller)
    {
        if (_stopped) throw new ObjectDisposedException(nameof(RabbitMqQueryChannel));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _shutdown.Token);
        var token = linked.Token;
        await _channelLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var channel = await GetChannelAsync(token).ConfigureAwait(false);
            // Acquisition and reply consumer setup can use most of the budget. Set expiry at the final handoff.
            if (query is { } item)
                properties = RabbitMqMessageFactory.CreateQueryProperties(item.Envelope, item.Request.TimeToLive);
            properties!.ReplyTo = DirectReplyTo;
            token.ThrowIfCancellationRequested();
            if (_stopped) throw new ObjectDisposedException(nameof(RabbitMqQueryChannel));
            await channel.BasicPublishAsync(string.Empty, queueName, true, properties, body, token).ConfigureAwait(false);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _stopped = true;
        return new ValueTask(Pending.ShutdownAsync(RetireAsync));
    }

    private async Task RetireAsync(CancellationToken deadline)
    {
        var cancel = Task.Run(_shutdown.Cancel);
        var entered = false;
        try
        {
            try
            {
                await _channelLock.WaitAsync(deadline).ConfigureAwait(false);
                entered = true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                // Retire a stalled channel. The outstanding publish still owns its lock until the SDK returns.
            }
            if (Interlocked.Exchange(ref _channel, null) is { } channel)
                await channel.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (entered) _channelLock.Release();
            await cancel.ConfigureAwait(false);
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
        if (_channel is { IsOpen: true } current) return current;
        if (Interlocked.Exchange(ref _channel, null) is { } old)
            await old.DisposeAsync().ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken).ConfigureAwait(false);
        _channel = channel;
        try
        {
            if (_stopped) throw new ObjectDisposedException(nameof(RabbitMqQueryChannel));
            cancellationToken.ThrowIfCancellationRequested();
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) =>
            {
                HandleAnswer(delivery.BasicProperties, delivery.Body);
                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(DirectReplyTo, autoAck: true, consumer, cancellationToken).ConfigureAwait(false);
            return channel;
        }
        catch
        {
            if (Interlocked.CompareExchange(ref _channel, null, channel) == channel)
                await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
