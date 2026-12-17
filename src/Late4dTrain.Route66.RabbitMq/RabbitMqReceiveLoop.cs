using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Capacity;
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
public partial class RabbitMqReceiveLoop : IAsyncDisposable, IReceiverProbe
{
    private readonly RabbitMqConnection _connection;
    private readonly string _queueName;
    private readonly ushort _maxConcurrentMessages;
    private readonly ushort _prefetchCount;
    private readonly ReceivedMessageProcessor _messages;
    private readonly BrokerEndpoint? _endpoint;
    private readonly IBrokerRecovery? _handoff;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly RabbitMqConnection _answerConnection;
    private int _callbacks;

    public string? EndpointId => _messages.Endpoint ?? _endpoint?.Id;
    public int ActiveCallbacks => Volatile.Read(ref _callbacks);

    /// <summary>Receive through a durable handoff while keeping settlement on this receiver.</summary>
    internal RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        BrokerEndpoint endpoint,
        IBrokerRecovery recovery,
        ILogger logger,
        Route66Metrics? metrics,
        RabbitMqConnection? answerConnection,
        TimeProvider clock,
        ushort? prefetchCount = null)
        : this(connection, queueName, maxConcurrentMessages, endpoint?.Processor ?? throw new ArgumentNullException(nameof(endpoint)),
            logger, metrics, answerConnection, clock, prefetchCount)
    {
        _endpoint = endpoint;
        _handoff = recovery ?? throw new ArgumentNullException(nameof(recovery));
    }

    // answerConnection publishes the answers to queries; by default, connection, which receives.
    public RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics = null,
        RabbitMqConnection? answerConnection = null)
        : this(connection, queueName, maxConcurrentMessages, messages, logger, metrics, answerConnection, TimeProvider.System)
    {
    }

    public RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics,
        RabbitMqConnection? answerConnection,
        TimeProvider clock)
        : this(connection, queueName, maxConcurrentMessages, messages, logger, metrics, answerConnection, clock, null)
    {
    }

    public RabbitMqReceiveLoop(
        RabbitMqConnection connection,
        string queueName,
        ushort maxConcurrentMessages,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics,
        RabbitMqConnection? answerConnection,
        TimeProvider clock,
        ushort? prefetchCount)
    {
        if (maxConcurrentMessages == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentMessages), maxConcurrentMessages, "At least one consumer worker is required.");
        }

        _connection = connection;
        _queueName = queueName;
        _maxConcurrentMessages = maxConcurrentMessages;
        _prefetchCount = prefetchCount == 0
            ? throw new ArgumentOutOfRangeException(nameof(prefetchCount), "Zero permits unlimited unacknowledged deliveries.")
            : prefetchCount ?? maxConcurrentMessages;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerConnection = answerConnection ?? connection;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _snapshot = new ReceiverSnapshot(_queueName, ReceiverState.Stopped, _clock.GetUtcNow(), ReceiverCause.None);
    }

    internal async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken deadline = default)
    {
        Interlocked.Increment(ref _callbacks);
        try
        {
            await ProcessAsync(channel, delivery, deadline);
        }
        finally
        {
            Interlocked.Decrement(ref _callbacks);
        }
    }

    private async Task ProcessAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken deadline)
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
            var validate = envelope is not null && _messages.RequiresReplyValidation(envelope);
            var replyTo = validate ? delivery.BasicProperties.ReplyTo : null;
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : validate && !_messages.Replies!.Allows(replyTo, null)
                    ? ReceiveResult.Rejected("Query reply destination is not allowed.")
                : _handoff is not null && _messages.IsRecoverable(envelope)
                    ? await _handoff.ProcessAsync(_endpoint!, envelope, cancellationToken)
                    : await _messages.ProcessAsync(envelope, cancellationToken);

            if (result.Answer is not null)
            {
                try
                {
                    await SendAnswerAsync(delivery.BasicProperties, result, validate ? replyTo : delivery.BasicProperties.ReplyTo,
                        cancellationToken);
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
            TaskCompletionSource<bool>? settled = null;
            if (exception is RequiredHandlerUnavailableException or BrokerOverloadedException)
            {
                // Close intake before the broker can redeliver this message. Retire the channel
                // off the callback only after this settlement attempt has finished.
                settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var cause = exception is BrokerOverloadedException ? ReceiverCause.Pressure : ReceiverCause.InvalidHandler;
                // The detached drain and replacement consumer must not retain the failed
                // delivery's activity, handler scope or other ambient application state.
                using var flow = ExecutionContext.IsFlowSuppressed() ? (AsyncFlowControl?)null : ExecutionContext.SuppressFlow();
                _ = HaltAsync(cause, CancellationToken.None, channel, settled.Task, (exception as BrokerOverloadedException)?.RetryAfter);
            }
            try
            {
                telemetry.Failed(exception);
                RabbitMqLog.MessageHandlingFailed(_logger, exception, delivery.BasicProperties.MessageId, _queueName);
                // RabbitMQ 4.3+ counts basic.reject toward a quorum queue's delivery limit. basic.nack would retry forever.
                await telemetry.SettleAsync(EndpointId ?? _queueName, "requeue", () => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true));
            }
            finally
            {
                settled?.TrySetResult(true);
            }
            return;
        }

        if (result.IsHandled)
        {
            await telemetry.SettleAsync(EndpointId ?? _queueName, "ack", () => channel.BasicAckAsync(delivery.DeliveryTag, multiple: false));
            return;
        }

        telemetry.Rejected(result.RejectionReason!);
        await telemetry.SettleAsync(EndpointId ?? _queueName, "reject", () => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false));
        RabbitMqLog.MessageRejected(_logger, delivery.BasicProperties.MessageId, _queueName, result.RejectionReason);
    }

    // A query without a reply_to has nowhere to send its answer. A rejected message may be a query too: if it has a
    // reply_to, its sender gets the failure instead of waiting until it times out.
    private async Task SendAnswerAsync(IReadOnlyBasicProperties query, ReceiveResult result, string? replyTo,
        CancellationToken cancellationToken)
    {
        var answer = result.Answer!;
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
            await _answerConnection.PublishUnpooledAsync(string.Empty, replyTo!, false,
                RabbitMqMessageFactory.CreateAnswerProperties(answer), answer.Data, cancellationToken);
            RabbitMqLog.AnswerSent(_logger, answer.CausationId!, _queueName, replyTo!);
        });
    }

    // Each start owns its in-flight work and its stop deadlines. A late cancellation from a previous
    // stop must never reach a restarted consumer.
    private sealed class Deliveries : IDisposable
    {
        private readonly TaskCompletionSource<bool> _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pending;
        private bool _draining;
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

        // Account for a callback before invoking it. A synchronous handler may ask the
        // receiver to pause before its first await. Late deliveries remain unacknowledged
        // for the retiring channel to return to the broker.
        public async Task TrackAsync(Func<Task> handle)
        {
            lock (_drained)
            {
                if (_draining)
                {
                    return;
                }
                _pending++;
            }

            try
            {
                await handle();
            }
            finally
            {
                lock (_drained)
                {
                    if (--_pending == 0 && _draining)
                    {
                        _drained.TrySetResult(true);
                    }
                }
            }
        }

        public Task DrainAsync()
        {
            lock (_drained)
            {
                _draining = true;
                return _pending == 0 ? Task.CompletedTask : _drained.Task;
            }
        }

        public void StopAccepting()
        {
            lock (_drained)
            {
                _draining = true;
            }
        }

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
