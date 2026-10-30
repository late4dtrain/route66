using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Late4dTrain.Route66.RabbitMq;

// Consumes one queue on its own channel and settles each message by what happened to it: acknowledged when handled,
// rejected when it can never be handled (dead-lettered if the queue has a dead-letter exchange), and returned to the
// queue for redelivery when a handler throws. Quorum queues dead-letter or drop a message once it reaches the queue's
// delivery limit.
public class RabbitMqReceiveLoop : IAsyncDisposable
{
    private readonly RabbitMqConnection _connection;
    private readonly string _queueName;
    private readonly ushort _maxConcurrentMessages;
    private readonly ReceivedMessageProcessor _messages;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly ConcurrentDictionary<Task, byte> _messagesBeingHandled = new();
    private IChannel? _channel;
    private string? _consumerTag;

    public RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics = null)
    {
        _connection = connection;
        _queueName = queueName;
        _maxConcurrentMessages = maxConcurrentMessages;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var channel = await _connection.CreateChannelAsync(
            new CreateChannelOptions(false, false, consumerDispatchConcurrency: _maxConcurrentMessages),
            cancellationToken);
        await channel.BasicQosAsync(0, _maxConcurrentMessages, false, cancellationToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => Track(HandleAsync(channel, delivery));

        _channel = channel;
        _consumerTag = await channel.BasicConsumeAsync(_queueName, autoAck: false, consumer, cancellationToken);
        RabbitMqLog.ReceivingStarted(_logger, _queueName);
    }

    // Stops new deliveries, waits for the messages being handled to finish, then closes the channel.
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var channel = _channel;
        if (channel is null)
        {
            return;
        }

        _channel = null;
        if (_consumerTag is not null && channel.IsOpen)
        {
            await channel.BasicCancelAsync(_consumerTag, cancellationToken: cancellationToken);
        }

        await Task.WhenAll(_messagesBeingHandled.Keys);
        await channel.CloseAsync(cancellationToken);
        await channel.DisposeAsync();
        RabbitMqLog.ReceivingStopped(_logger, _queueName);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    internal async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery)
    {
        var envelope = RabbitMqMessageReader.TryRead(delivery.BasicProperties, delivery.Body, out var unreadableReason);
        var destination = RabbitMqTelemetry.ProcessDestination(delivery.Exchange, delivery.RoutingKey, _queueName);
        using var telemetry = MessageProcessTelemetry.Start(_metrics, RabbitMqTelemetry.MessagingSystem, destination, null, envelope);
        if (delivery.RoutingKey.Length > 0)
        {
            telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, delivery.RoutingKey);
        }

        telemetry.SetTag(RabbitMqTelemetry.DeliveryTagTag, (long)delivery.DeliveryTag);

        ReceiveResult result;
        try
        {
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : await _messages.ProcessAsync(envelope, delivery.CancellationToken);
        }
        catch (Exception exception)
        {
            telemetry.Failed(exception);
            RabbitMqLog.MessageHandlingFailed(_logger, exception, delivery.BasicProperties.MessageId, _queueName);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true);
            return;
        }

        if (result.IsHandled)
        {
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
            return;
        }

        telemetry.Rejected(result.RejectionReason!);
        RabbitMqLog.MessageRejected(_logger, delivery.BasicProperties.MessageId, _queueName, result.RejectionReason);
        await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
    }

    private Task Track(Task messageBeingHandled)
    {
        _messagesBeingHandled.TryAdd(messageBeingHandled, 0);
        messageBeingHandled.ContinueWith(
            handled => _messagesBeingHandled.TryRemove(handled, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return messageBeingHandled;
    }
}
