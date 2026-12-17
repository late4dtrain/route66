using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Late4dTrain.Route66.RabbitMq;

// Declares the queues, exchanges and bindings an application uses when they don't exist yet, for development
// environments; EnsureCreated() calls it at startup. Queues and exchanges that exist are left alone, whatever their
// arguments, because declaring one with different arguments would fail. Needs the configure permission.
public class RabbitMqEntityCreator
{
    private const string DeadLetterQueueSuffix = ".dead-letter";

    private static readonly CreateChannelOptions ChannelOptions = new(false, false);

    private readonly RabbitMqConnection _connection;
    private readonly ILogger _logger;

    public RabbitMqEntityCreator(RabbitMqConnection connection, ILogger logger)
    {
        _connection = connection;
        _logger = logger;
    }

    // Where a queue created here dead-letters the messages it rejects or gives up on.
    public static string GetDeadLetterQueueName(string queueName)
    {
        return queueName + DeadLetterQueueSuffix;
    }

    // A new queue is a durable quorum queue, which delayed delivery (scheduling) and the delivery limit need, with its own
    // dead-letter queue, reached through the default exchange. Returns whether it created the queue.
    public Task<bool> EnsureQueueCreatedAsync(string queueName, CancellationToken cancellationToken = default)
        => EnsureQueueCreatedAsync(queueName, GetDeadLetterQueueName(queueName), cancellationToken);

    internal async Task<bool> EnsureQueueCreatedAsync(string queueName, string deadLetterQueueName, CancellationToken cancellationToken)
    {
        if (await ExistsAsync(channel => channel.QueueDeclarePassiveAsync(queueName, cancellationToken), cancellationToken))
        {
            return false;
        }

        await using var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken);
        if (!await ExistsAsync(deadLetterChannel => deadLetterChannel.QueueDeclarePassiveAsync(deadLetterQueueName, cancellationToken), cancellationToken))
        {
            await channel.QueueDeclareAsync(deadLetterQueueName, durable: true, exclusive: false, autoDelete: false,
                arguments: QuorumQueueArguments(), cancellationToken: cancellationToken);
        }

        var arguments = QuorumQueueArguments();
        arguments["x-dead-letter-exchange"] = string.Empty;
        arguments["x-dead-letter-routing-key"] = deadLetterQueueName;
        await channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false,
            arguments: arguments, cancellationToken: cancellationToken);

        RabbitMqLog.QueueCreated(_logger, queueName, deadLetterQueueName);
        return true;
    }

    // A new exchange is a durable topic exchange: it routes on the whole routing key, or on patterns such as "dinner.*".
    public async Task EnsureExchangeCreatedAsync(string exchangeName, CancellationToken cancellationToken = default)
    {
        if (await ExistsAsync(channel => channel.ExchangeDeclarePassiveAsync(exchangeName, cancellationToken), cancellationToken))
        {
            return;
        }

        await using var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken);
        await channel.ExchangeDeclareAsync(exchangeName, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);

        RabbitMqLog.ExchangeCreated(_logger, exchangeName);
    }

    // The queue and the exchange have to exist. RabbitMQ ignores a binding that already exists.
    public async Task EnsureBindingCreatedAsync(string queueName, string exchangeName, string bindingKey, CancellationToken cancellationToken = default)
    {
        await using var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken);
        await channel.QueueBindAsync(queueName, exchangeName, bindingKey, cancellationToken: cancellationToken);
        RabbitMqLog.BindingCreated(_logger, queueName, exchangeName, bindingKey);
    }

    private static Dictionary<string, object?> QuorumQueueArguments()
    {
        return new Dictionary<string, object?> { ["x-queue-type"] = "quorum" };
    }

    // A passive declare fails with 404 when the queue or exchange is missing, and the broker closes the channel, so every
    // check gets a channel of its own.
    private async Task<bool> ExistsAsync(Func<IChannel, Task> declarePassive, CancellationToken cancellationToken)
    {
        var channel = await _connection.CreateChannelAsync(ChannelOptions, cancellationToken);
        try
        {
            await declarePassive(channel);
            return true;
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == Constants.NotFound)
        {
            return false;
        }
        finally
        {
            await channel.DisposeAsync();
        }
    }
}
