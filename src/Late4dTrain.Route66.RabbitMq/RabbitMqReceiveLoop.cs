using System;
using System.Collections.Concurrent;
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
// delivery limit. A query is answered to its reply_to, through the default exchange, before it is acknowledged.
public class RabbitMqReceiveLoop : IAsyncDisposable
{
    private readonly RabbitMqConnection _connection;
    private readonly string _queueName;
    private readonly ushort _maxConcurrentMessages;
    private readonly ReceivedMessageProcessor _messages;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly RabbitMqConnection _answerConnection;
    private readonly ConcurrentDictionary<Task, byte> _messagesBeingHandled = new();
    private IChannel? _channel;
    private string? _consumerTag;

    // answerConnection publishes the answers to queries; by default, connection, which receives.
    public RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics = null,
        RabbitMqConnection? answerConnection = null)
    {
        _connection = connection;
        _queueName = queueName;
        _maxConcurrentMessages = maxConcurrentMessages;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerConnection = answerConnection ?? connection;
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

            if (result.Answer is not null)
            {
                await SendAnswerAsync(delivery.BasicProperties, result, delivery.CancellationToken);
            }
        }
        catch (Exception exception)
        {
            telemetry.Failed(exception);
            RabbitMqLog.MessageHandlingFailed(_logger, exception, delivery.BasicProperties.MessageId, _queueName);
            // RabbitMQ 4.3+ counts basic.reject toward a quorum queue's delivery limit. basic.nack would retry forever.
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true);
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

    // A query without a reply_to has nowhere to send its answer. A rejected message may be a query too: if it has a
    // reply_to, its sender gets the failure instead of waiting until it times out.
    private async Task SendAnswerAsync(IReadOnlyBasicProperties query, ReceiveResult result, CancellationToken cancellationToken)
    {
        var answer = result.Answer!;
        var replyTo = query.ReplyTo;
        if (string.IsNullOrEmpty(replyTo))
        {
            if (result.IsHandled)
            {
                RabbitMqLog.AnswerNotSent(_logger, query.MessageId, _queueName);
            }

            return;
        }

        var destination = RabbitMqTelemetry.AnswerDestination(replyTo!, out var temporary);
        await MessageSendTelemetry.RecordAsync(_metrics, RabbitMqTelemetry.MessagingSystem, "publish", destination, async telemetry =>
        {
            telemetry.SetTag(RabbitMqTelemetry.RoutingKeyTag, replyTo);
            if (temporary)
            {
                telemetry.SetTag(RabbitMqTelemetry.TemporaryDestinationTag, true);
            }

            telemetry.SetMessage(answer);

            // Not mandatory: when the sender has stopped waiting, its reply_to is gone, and the answer is dropped.
            await _answerConnection.PublishAsync(string.Empty, replyTo!, false, RabbitMqMessageFactory.CreateAnswerProperties(answer), answer.Data, cancellationToken);
            RabbitMqLog.AnswerSent(_logger, answer.CausationId!, _queueName, replyTo!);
        });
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
