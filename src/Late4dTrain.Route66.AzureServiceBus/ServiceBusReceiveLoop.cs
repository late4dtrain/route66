using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.AzureServiceBus;

// Receives from one queue or subscription and settles each message by what happened to it: completed when handled,
// dead-lettered when it can never be handled, and abandoned for redelivery when a handler throws. Service Bus moves a
// message to the dead-letter queue itself once it has been delivered MaxDeliveryCount times. A query is answered to its
// ReplyTo and ReplyToSessionId before it is completed.
public class ServiceBusReceiveLoop : IAsyncDisposable, IReceivePathProbe
{
    // The dead-letter reason Route66 gives a message it rejects; the description says why.
    public const string RejectedDeadLetterReason = "Route66.Rejected";

    private readonly ServiceBusProcessor? _processor;
    private readonly ServiceBusSessionProcessor? _sessions;
    private readonly ReceivedMessageProcessor _messages;
    private readonly BrokerEndpoint? _endpoint;
    private readonly IBrokerRecovery? _handoff;
    private readonly ILogger _logger;
    private readonly Route66Metrics _metrics;
    private readonly string _destinationName;
    private readonly string? _subscriptionName;
    private readonly Func<string, ServiceBusSender>? _answerSenders;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _state = new();
    private volatile ReceiverSnapshot _snapshot;
    private volatile ReceivePathSnapshot _receivePath = new();
    private CancellationTokenSource? _cooldown;
    private int _stops;
    private bool _disposed;

    /// <summary>Receive through a durable handoff while keeping settlement on this receiver.</summary>
    internal ServiceBusReceiveLoop(
        ServiceBusProcessor processor,
        BrokerEndpoint endpoint,
        IBrokerRecovery recovery,
        ILogger logger,
        Route66Metrics? metrics,
        Func<string, ServiceBusSender>? answerSenders,
        TimeProvider clock)
        : this(processor, endpoint?.Processor ?? throw new ArgumentNullException(nameof(endpoint)),
            logger, metrics, answerSenders, clock)
    {
        _endpoint = endpoint;
        _handoff = recovery ?? throw new ArgumentNullException(nameof(recovery));
    }

    // answerSenders returns a sender for the queue a query's answer goes to; without it, answers can't be sent.
    public ServiceBusReceiveLoop(
        ServiceBusProcessor processor,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics = null,
        Func<string, ServiceBusSender>? answerSenders = null)
        : this(processor, messages, logger, metrics, answerSenders, TimeProvider.System)
    {
    }

    public ServiceBusReceiveLoop(
        ServiceBusProcessor processor,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics,
        Func<string, ServiceBusSender>? answerSenders,
        TimeProvider clock)
    {
        _processor = processor;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerSenders = answerSenders;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _snapshot = new ReceiverSnapshot(EntityPath, ReceiverState.Stopped, _clock.GetUtcNow(), ReceiverCause.None);
        (_destinationName, _subscriptionName) = ServiceBusTelemetry.SplitEntityPath(processor.EntityPath);
        _processor.ProcessMessageAsync += args => OnDeliveryAsync(new Delivery(args));
        _processor.ProcessErrorAsync += HandleErrorAsync;
    }

    internal ServiceBusReceiveLoop(ServiceBusSessionProcessor sessions, ReceivedMessageProcessor messages,
        BrokerEndpoint? endpoint, IBrokerRecovery? recovery, ILogger logger, Route66Metrics metrics, TimeProvider clock)
    {
        _sessions = sessions;
        _messages = messages;
        _endpoint = endpoint;
        _handoff = recovery;
        _logger = logger;
        _metrics = metrics;
        _clock = clock;
        _snapshot = new ReceiverSnapshot(EntityPath, ReceiverState.Stopped, _clock.GetUtcNow(), ReceiverCause.None);
        (_destinationName, _subscriptionName) = ServiceBusTelemetry.SplitEntityPath(EntityPath);
        sessions.ProcessMessageAsync += args => OnDeliveryAsync(new Delivery(args));
        sessions.ProcessErrorAsync += HandleErrorAsync;
    }

    // "{queue}" or "{topic}/Subscriptions/{subscription}".
    internal string EntityPath => _processor?.EntityPath ?? _sessions!.EntityPath;
    internal bool UsesSessions => _sessions is not null;

    public ReceiverSnapshot Snapshot => _snapshot;
    public ReceivePathSnapshot ReceivePath => _receivePath;

    /// <summary>After an independent receive check succeeds, submit the snapshot taken before that check.
    /// A newer error or lifecycle change invalidates the evidence. Queue depth is not receive evidence.</summary>
    public bool ConfirmReceivePath(ReceivePathSnapshot observed)
    {
        lock (_state)
        {
            if (_disposed || Snapshot.State != ReceiverState.Active || observed != _receivePath) return false;
            _receivePath = new ReceivePathSnapshot(lastRecoveryAtUtc: _clock.GetUtcNow());
            return true;
        }
    }

    public string? EndpointId => _messages.Endpoint ?? _endpoint?.Id;
    public int ActiveCallbacks => Volatile.Read(ref _callbacks);
    private int _callbacks;

    public void ValidateHandlers() => _messages.ValidateHandlers(EntityPath);

    // State changes and stop requests are short and synchronous. Processor operations run outside
    // the state lock because StopProcessingAsync waits for the processor's callbacks to return.
    private void Transition(ReceiverState state, ReceiverCause cause = ReceiverCause.None)
    {
        // Invalidate an outstanding check without treating a quiet restart as proof of recovery.
        _receivePath = new ReceivePathSnapshot(_receivePath.ConsecutiveErrors, _receivePath.FirstFailureAtUtc,
            _receivePath.LastRecoveryAtUtc);
        _snapshot = new ReceiverSnapshot(EntityPath, state, _clock.GetUtcNow(), cause);
        // The cooldown token also governs automatic SDK startup. Only a competing
        // lifecycle request should cancel it, not the restart's own transitions.
        if (state is ReceiverState.Paused or ReceiverState.Stopping) _cooldown?.Cancel();
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => StartCoreAsync(cancellationToken, null);

    private async Task StartCoreAsync(CancellationToken cancellationToken, ReceiverSnapshot? resume)
    {
        if (Snapshot.State == ReceiverState.Stopping)
        {
            return;
        }
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            lock (_state)
            {
                // A manual pause, stop, start or disposal supersedes this automatic resume.
                if (resume is not null && Snapshot != resume) return;
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(ServiceBusReceiveLoop));
                }
                if (_stops != 0 || Snapshot.State is ReceiverState.Active or ReceiverState.Stopping)
                {
                    return;
                }
                if (Snapshot.Cause == ReceiverCause.RetirementFailed)
                {
                    throw new InvalidOperationException($"Complete StopAsync for {EntityPath} before restarting the processor.");
                }
                if (resume is null) _cooldown?.Cancel();
                Transition(ReceiverState.Starting);
            }

            try
            {
                ValidateHandlers();
                await (_processor?.StartProcessingAsync(cancellationToken) ?? _sessions!.StartProcessingAsync(cancellationToken));
            }
            catch (Exception exception)
            {
                lock (_state)
                {
                    if (_stops == 0 && Snapshot.State == ReceiverState.Starting)
                    {
                        Transition(ReceiverState.Faulted, exception is RequiredHandlerUnavailableException
                            ? ReceiverCause.InvalidHandler : ReceiverCause.StartFailed);
                    }
                }
                throw;
            }

            lock (_state)
            {
                if (Snapshot.State != ReceiverState.Starting)
                {
                    return;
                }
                Transition(ReceiverState.Active);
            }
            ServiceBusLog.ReceivingStarted(_logger, EntityPath);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Pause intake and drain the processor. StartAsync validates the route before resuming.</summary>
    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        HaltAsync(ReceiverCause.Pressure, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        HaltAsync(ReceiverCause.None, cancellationToken);

    private async Task HaltAsync(ReceiverCause cause, CancellationToken token, Task? settlement = null, TimeSpan? retryAfter = null)
    {
        Task enter;
        ReceiverSnapshot? resume = null;
        bool joinDrain;
        lock (_state)
        {
            joinDrain = Snapshot.State == ReceiverState.Paused && cause == ReceiverCause.Pressure && settlement is null;
            if (joinDrain)
            {
                // An operator takes ownership of a pressure pause. Wait for the existing SDK
                // drain, even when the delivery which triggered it is still settling.
                if (Snapshot.Cause == ReceiverCause.Pressure) Transition(ReceiverState.Paused, cause);
                if (_stops == 0) return;
            }
            else if (Snapshot is { State: ReceiverState.Paused, Cause: ReceiverCause.Pressure } && cause == ReceiverCause.InvalidHandler)
            {
                Transition(ReceiverState.Paused, cause);
                return;
            }
            else if (_disposed || Snapshot.State == ReceiverState.Stopped ||
                settlement is not null && Snapshot.State == ReceiverState.Faulted ||
                cause != ReceiverCause.None && Snapshot.State is ReceiverState.Paused or ReceiverState.Stopping)
            {
                return;
            }
            _stops++;
            enter = _lifecycle.WaitAsync(joinDrain ? token : CancellationToken.None);
            if (!joinDrain) Transition(cause == ReceiverCause.None ? ReceiverState.Stopping : ReceiverState.Paused, cause);
            if (cause == ReceiverCause.Pressure && settlement is not null) resume = Snapshot;
        }

        if (settlement is not null)
        {
            await settlement.ConfigureAwait(false);
        }
        try
        {
            await enter;
            if (joinDrain)
            {
                if (Snapshot.Cause == ReceiverCause.RetirementFailed)
                    throw new InvalidOperationException($"The processor for {EntityPath} failed to drain. Complete StopAsync before restarting.");
                return;
            }
            if (_disposed || Snapshot.State == ReceiverState.Stopped)
            {
                return;
            }
            await (_processor?.StopProcessingAsync(token) ?? _sessions!.StopProcessingAsync(token));
            lock (_state)
            {
                if (cause == ReceiverCause.None)
                {
                    Transition(ReceiverState.Stopped);
                }
            }
            ServiceBusLog.ReceivingStopped(_logger, EntityPath);
        }
        catch (Exception exception) when (!joinDrain)
        {
            lock (_state)
            {
                if (Snapshot.State != ReceiverState.Stopping || cause == ReceiverCause.None)
                {
                    Transition(ReceiverState.Faulted, ReceiverCause.RetirementFailed);
                }
            }
            if (settlement is null)
            {
                throw;
            }
            ServiceBusLog.ReceivingFailed(_logger, exception, EntityPath, "pause");
            return;
        }
        finally
        {
            lock (_state)
            {
                _stops--;
            }
            if (enter.IsCompletedSuccessfully) _lifecycle.Release();
        }
        if (resume is not null) await ResumeAfterPressureAsync(resume, retryAfter);
    }

    private async Task ResumeAfterPressureAsync(ReceiverSnapshot paused, TimeSpan? retryAfter)
    {
        // Delay only after SDK shutdown has drained callbacks and released the lifecycle semaphore.
        using var cooldown = new CancellationTokenSource();
        lock (_state)
        {
            if (Snapshot != paused) return;
            _cooldown = cooldown;
        }
        try
        {
            var minimum = TimeSpan.FromSeconds(5);
            await _clock.Delay(retryAfter > minimum ? retryAfter.Value : minimum, cooldown.Token);
            await StartCoreAsync(cooldown.Token, paused);
        }
        catch (OperationCanceledException) when (cooldown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ServiceBusLog.ReceivingFailed(_logger, exception, EntityPath, "resume");
        }
        finally
        {
            lock (_state)
            {
                if (_cooldown == cooldown) _cooldown = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task enter;
        lock (_state)
        {
            // Cancel an automatic restart before waiting for its lifecycle turn.
            enter = _lifecycle.WaitAsync();
            if (!_disposed) Transition(ReceiverState.Stopping);
        }
        await enter;
        try
        {
            lock (_state)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
            }
            await (_processor?.DisposeAsync() ?? _sessions!.DisposeAsync());
            lock (_state) Transition(ReceiverState.Stopped);
        }
        catch
        {
            lock (_state) Transition(ReceiverState.Faulted, ReceiverCause.RetirementFailed);
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // The SDK uses unrelated classes for ordinary and session callbacks. Keep settlement on
    // the original callback so the session lock and the processor's settlement state stay valid.
    private readonly struct Delivery
    {
        private readonly ProcessMessageEventArgs? _ordinary;
        private readonly ProcessSessionMessageEventArgs? _session;

        public Delivery(ProcessMessageEventArgs args) : this() => _ordinary = args;
        public Delivery(ProcessSessionMessageEventArgs args) : this() => _session = args;
        public ServiceBusReceivedMessage Message => _ordinary?.Message ?? _session!.Message;
        public CancellationToken CancellationToken => _ordinary?.CancellationToken ?? _session!.CancellationToken;

        public ValueTask CompleteAsync() => new(_ordinary is not null
            ? _ordinary.CompleteMessageAsync(Message, CancellationToken)
            : _session!.CompleteMessageAsync(Message, CancellationToken));

        public ValueTask AbandonAsync() => new(_ordinary is not null
            ? _ordinary.AbandonMessageAsync(Message, cancellationToken: CancellationToken)
            : _session!.AbandonMessageAsync(Message, cancellationToken: CancellationToken));

        public ValueTask RejectAsync(string? reason) => new(_ordinary is not null
            ? _ordinary.DeadLetterMessageAsync(Message, RejectedDeadLetterReason, reason, CancellationToken)
            : _session!.DeadLetterMessageAsync(Message, RejectedDeadLetterReason, reason, CancellationToken));
    }

    private Task OnDeliveryAsync(Delivery args)
    {
        // A failed or cancelled stop can leave the SDK running while the loop is faulted.
        // Restrict admission to a live generation, including callbacks during SDK startup.
        if (Snapshot.State is ReceiverState.Starting or ReceiverState.Active)
        {
            // Intake succeeded even if parsing, handling or settlement fails later.
            var observed = _receivePath;
            if (observed.ConsecutiveErrors > 0 && !args.CancellationToken.IsCancellationRequested)
            {
                lock (_state)
                {
                    if (_receivePath == observed && Snapshot.State is ReceiverState.Starting or ReceiverState.Active)
                        _receivePath = new ReceivePathSnapshot(lastRecoveryAtUtc: _clock.GetUtcNow());
                }
            }
            return HandleAsync(args);
        }

        // DI disables auto-completion. A late delivery stays unsettled until its lock is
        // released or expires. If a manual processor would complete it, fail the callback.
        return (_processor?.AutoCompleteMessages ?? _sessions!.AutoCompleteMessages)
            ? Task.FromException(new InvalidOperationException("Disable AutoCompleteMessages when the Route66 receiver owns settlement."))
            : Task.CompletedTask;
    }

    internal Task HandleAsync(ProcessMessageEventArgs args) => HandleAsync(new Delivery(args));

    internal Task HandleAsync(ProcessSessionMessageEventArgs args) => HandleAsync(new Delivery(args));

    private async Task HandleAsync(Delivery args)
    {
        Interlocked.Increment(ref _callbacks);
        try
        {
            await ProcessAsync(args);
        }
        finally
        {
            Interlocked.Decrement(ref _callbacks);
        }
    }

    private async Task ProcessAsync(Delivery args)
    {
        var message = args.Message;
        var envelope = ServiceBusMessageReader.TryRead(message, out var unreadableReason, UsesSessions);
        using var telemetry = MessageProcessTelemetry.Start(_metrics, ServiceBusTelemetry.MessagingSystem, _destinationName, _subscriptionName, envelope);
        // DeliveryCount throws if the incoming AMQP header omits the count.
        if (message.GetRawAmqpMessage().Header.DeliveryCount.HasValue)
        {
            telemetry.SetTag(ServiceBusTelemetry.DeliveryCountTag, message.DeliveryCount);
        }

        telemetry.SetTag(ServiceBusTelemetry.EnqueuedTimeTag, message.EnqueuedTime.ToUnixTimeSeconds());

        ReceiveResult result;
        try
        {
            // Use the same address for validation and sending, even across an asynchronous callback.
            var validate = envelope is not null && _messages.RequiresReplyValidation(envelope);
            var queue = validate ? message.ReplyTo : null;
            var session = validate ? message.ReplyToSessionId : null;
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : validate && !_messages.Replies!.Allows(queue, session)
                    ? ReceiveResult.Rejected("Query reply destination is not allowed.")
                : _handoff is not null && _messages.IsRecoverable(envelope)
                    ? await _handoff.ProcessAsync(_endpoint!, envelope, args.CancellationToken)
                    : await _messages.ProcessAsync(envelope, args.CancellationToken);

            if (result.Answer is not null)
            {
                try
                {
                    await SendAnswerAsync(message, result, validate ? queue : message.ReplyTo,
                        validate ? session : message.ReplyToSessionId, args.CancellationToken);
                }
                catch (Exception exception) when (!result.IsHandled)
                {
                    // A failed reply must not turn a permanent rejection into a retry.
                    ServiceBusLog.RejectionReplyFailed(_logger, exception, message.MessageId, EntityPath);
                }
                catch (Exception exception) when (_messages.Replies is not null && !args.CancellationToken.IsCancellationRequested &&
                    exception is ArgumentException or ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound })
                {
                    result = ReceiveResult.Rejected("Query reply destination is unavailable.");
                }
            }
        }
        catch (Exception exception)
        {
            TaskCompletionSource<bool>? settled = null;
            if (exception is RequiredHandlerUnavailableException or BrokerOverloadedException)
            {
                // Reject new callbacks before abandoning the message. StopProcessingAsync must
                // run outside this callback and must leave its settlement token usable.
                settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var cause = exception is BrokerOverloadedException ? ReceiverCause.Pressure : ReceiverCause.InvalidHandler;
                // The suspended drain and a new processor must not inherit this delivery's
                // activity, message scope or request-local state. Restore flow before settlement.
                using var detached = ExecutionContext.IsFlowSuppressed() ? (AsyncFlowControl?)null : ExecutionContext.SuppressFlow();
                _ = HaltAsync(cause, CancellationToken.None, settled.Task, (exception as BrokerOverloadedException)?.RetryAfter);
            }
            try
            {
                telemetry.Failed(exception);
                ServiceBusLog.MessageHandlingFailed(_logger, exception, message.MessageId, EntityPath);
                await telemetry.SettleAsync(EndpointId ?? EntityPath, "abandon", args.AbandonAsync);
            }
            finally
            {
                settled?.TrySetResult(true);
            }
            return;
        }

        if (result.IsHandled)
        {
            await telemetry.SettleAsync(EndpointId ?? EntityPath, "complete", args.CompleteAsync);
            return;
        }

        telemetry.Rejected(result.RejectionReason!);
        await telemetry.SettleAsync(EndpointId ?? EntityPath, "dead_letter", () => args.RejectAsync(result.RejectionReason));
        ServiceBusLog.MessageDeadLettered(_logger, message.MessageId, EntityPath, result.RejectionReason);
    }

    // A query without a ReplyTo has nowhere to send its answer. A rejected message may be a query too: if it has a
    // ReplyTo, its sender gets the failure instead of waiting until it times out. The answer lives as long as the query.
    private async Task SendAnswerAsync(ServiceBusReceivedMessage query, ReceiveResult result, string? queue,
        string? session, CancellationToken cancellationToken)
    {
        var answer = result.Answer!;
        if (string.IsNullOrEmpty(queue) || _answerSenders is null)
        {
            if (result.IsHandled)
            {
                ServiceBusLog.AnswerNotSent(_logger, query.MessageId, EntityPath);
            }

            return;
        }

        var sender = _answerSenders(queue);
        await MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", queue, async telemetry =>
        {
            telemetry.SetMessage(answer);
            var answerMessage = ServiceBusMessageFactory.Create(answer);
            answerMessage.SessionId = session;
            if (query.TimeToLive < TimeSpan.MaxValue)
            {
                answerMessage.TimeToLive = query.TimeToLive;
            }

            await sender.SendMessageAsync(answerMessage, cancellationToken);
            ServiceBusLog.AnswerSent(_logger, answer.CausationId!, EntityPath, queue, session);
        });
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        // A transient error on a running processor is handled by the SDK. Only a processor that
        // has actually stopped can be restarted by the caller.
        lock (_state)
        {
            if (Snapshot.State is ReceiverState.Starting or ReceiverState.Active &&
                args.ErrorSource is ServiceBusErrorSource.Receive or ServiceBusErrorSource.AcceptSession &&
                !args.CancellationToken.IsCancellationRequested && args.Exception is not OperationCanceledException &&
                !(args.ErrorSource == ServiceBusErrorSource.AcceptSession &&
                    args.Exception is ServiceBusException { Reason: ServiceBusFailureReason.ServiceTimeout }))
            {
                var count = _receivePath.ConsecutiveErrors;
                var first = _receivePath.FirstFailureAtUtc ?? _clock.GetUtcNow();
                var recovered = _receivePath.LastRecoveryAtUtc;
                _receivePath = new ReceivePathSnapshot(count == int.MaxValue ? count : count + 1,
                    first < recovered ? recovered : first, recovered);
            }
            if (Snapshot.State == ReceiverState.Active && !(_processor?.IsProcessing ?? _sessions!.IsProcessing))
            {
                Transition(ReceiverState.Faulted, ReceiverCause.ReceiveFailed);
            }
        }
        ServiceBusLog.ReceivingFailed(_logger, args.Exception, args.EntityPath, args.ErrorSource.ToString());
        return Task.CompletedTask;
    }
}
