using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile Deliveries? _deliveries;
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
        if (maxConcurrentMessages == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentMessages), maxConcurrentMessages, "At least one consumer worker is required.");
        }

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
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_channel is not null)
            {
                return;
            }

            var channel = await _connection.CreateChannelAsync(
                new CreateChannelOptions(false, false, consumerDispatchConcurrency: _maxConcurrentMessages),
                cancellationToken);
            var deliveries = new Deliveries();
            try
            {
                await channel.BasicQosAsync(0, _maxConcurrentMessages, false, cancellationToken);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, delivery) => deliveries.Track(HandleAsync(channel, delivery, deliveries.Deadline));

                _consumerTag = await channel.BasicConsumeAsync(_queueName, autoAck: false, consumer, cancellationToken);
                _channel = channel;
                _deliveries = deliveries;
            }
            catch
            {
                using (deliveries)
                {
                    await channel.DisposeAsync();
                }
                throw;
            }

            RabbitMqLog.ReceivingStarted(_logger, _queueName);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Stops new deliveries, waits for the messages being handled to finish, then closes the channel.
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // A second stop can supply a deadline while the first stop is already draining this consumer.
        var current = _deliveries;
        current?.RegisterDeadline(cancellationToken);
        await _lifecycle.WaitAsync();
        try
        {
            var channel = _channel;
            var deliveries = _deliveries;
            if (channel is null || deliveries is null || (current is not null && current != deliveries))
            {
                return;
            }

            if (current is null)
            {
                // StartAsync was still setting up the consumer when this stop began.
                deliveries.RegisterDeadline(cancellationToken);
            }

            try
            {
                if (_consumerTag is not null && channel.IsOpen)
                {
                    await channel.BasicCancelAsync(_consumerTag, cancellationToken: cancellationToken);
                }

                await deliveries.DrainAsync();
                if (channel.IsOpen)
                {
                    await channel.CloseAsync(cancellationToken);
                }
            }
            finally
            {
                _channel = null;
                _consumerTag = null;
                _deliveries = null;
                using (deliveries)
                {
                    await channel.DisposeAsync();
                }
            }

            RabbitMqLog.ReceivingStopped(_logger, _queueName);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    internal async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken deadline = default)
    {
        using var linked = deadline.CanBeCanceled && delivery.CancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(deadline, delivery.CancellationToken)
            : null;
        var cancellationToken = linked?.Token ?? (deadline.CanBeCanceled ? deadline : delivery.CancellationToken);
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
                : await _messages.ProcessAsync(envelope, cancellationToken);

            if (result.Answer is not null)
            {
                try
                {
                    await SendAnswerAsync(delivery.BasicProperties, result, cancellationToken);
                }
                catch (Exception exception) when (!result.IsHandled)
                {
                    // A failed reply must not turn a permanent rejection into a retry.
                    RabbitMqLog.RejectionReplyFailed(_logger, exception, delivery.BasicProperties.MessageId, _queueName);
                }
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

    // Each start owns its in-flight work and its stop deadlines. A late cancellation from a previous
    // stop must never reach a restarted consumer.
    private sealed class Deliveries : IDisposable
    {
        private readonly ConcurrentDictionary<Task, byte> _pending = new();
        private readonly CancellationTokenSource _deadline = new();
        private List<CancellationTokenRegistration>? _registrations = new();

        public Deliveries() => Deadline = _deadline.Token;

        public CancellationToken Deadline { get; }

        public void RegisterDeadline(CancellationToken token)
        {
            if (token.CanBeCanceled)
            {
                lock (_deadline)
                {
                    _registrations?.Add(token.Register(_deadline.Cancel));
                }
            }
        }

        public Task Track(Task handling)
        {
            _pending.TryAdd(handling, 0);
            handling.ContinueWith(
                handled => _pending.TryRemove(handled, out _),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return handling;
        }

        public Task DrainAsync() => Task.WhenAll(_pending.Keys);

        public void Dispose()
        {
            List<CancellationTokenRegistration> registrations;
            lock (_deadline)
            {
                registrations = _registrations!;
                _registrations = null;
            }

            foreach (var registration in registrations)
            {
                registration.Dispose();
            }

            _deadline.Dispose();
        }
    }
}
