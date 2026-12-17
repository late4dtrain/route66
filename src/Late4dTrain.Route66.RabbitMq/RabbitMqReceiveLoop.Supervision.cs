using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Receiving;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Late4dTrain.Route66.RabbitMq;

public partial class RabbitMqReceiveLoop
{
    // Broker callbacks can run while a lifecycle operation is waiting for the broker. They
    // update state synchronously, but never wait on the lifecycle semaphore or close a channel.
    private readonly object _state = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly TimeProvider _clock;
    private volatile ReceiverSnapshot _snapshot;
    private CancellationTokenSource? _recovery;
    private CancellationTokenSource? _pressureResume;
    private Subscription? _current;
    private int _stops;
    private bool _disposed;
    private bool _retirementFailed;

    private sealed class Subscription
    {
        public Subscription(IChannel channel) => Channel = channel;

        public IChannel Channel { get; }
        public Deliveries Deliveries { get; } = new();
        public string? Tag { get; set; }
        public bool RegistrationSeen { get; set; }
        public object? Loss { get; set; }
        public bool Retiring { get; set; }
    }

    public ReceiverSnapshot Snapshot => _snapshot;

    public void ValidateHandlers() => _messages.ValidateHandlers(_queueName);

    private void Transition(ReceiverState state, ReceiverCause cause = ReceiverCause.None)
    {
        _snapshot = new ReceiverSnapshot(_queueName, state, _clock.GetUtcNow(), cause);
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => StartAsync(cancellationToken, null);

    private async Task StartAsync(CancellationToken cancellationToken, CancellationTokenSource? resume)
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
                if (resume is not null && _pressureResume != resume) return;
                if (resume is null)
                {
                    _pressureResume?.Cancel();
                    _pressureResume = null;
                }
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(RabbitMqReceiveLoop));
                }
                if (_retirementFailed)
                {
                    throw new InvalidOperationException($"Cannot restart {_queueName} while the previous channel's retirement is uncertain.");
                }
                if (_stops != 0 || Snapshot.State is ReceiverState.Active or ReceiverState.Recovering)
                {
                    return;
                }
                _recovery?.Dispose();
                _recovery = new CancellationTokenSource();
                Transition(ReceiverState.Starting);
            }

            try
            {
                ValidateHandlers();
                await SubscribeAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                lock (_state)
                {
                    if (_stops == 0 && !_retirementFailed)
                    {
                        Transition(ReceiverState.Faulted, exception is RequiredHandlerUnavailableException
                            ? ReceiverCause.InvalidHandler : ReceiverCause.StartFailed);
                    }
                }
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task SubscribeAsync(CancellationToken token)
    {
        var channel = await _connection.CreateChannelAsync(
            new CreateChannelOptions(false, false, consumerDispatchConcurrency: _maxConcurrentMessages), token);
        var sub = new Subscription(channel);
        lock (_state)
        {
            _current = sub;
            if (_stops != 0)
            {
                sub.Deliveries.StopAccepting();
            }
        }
        try
        {
            await channel.BasicQosAsync(0, _prefetchCount, false, token);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, delivery) => sub.Deliveries.TrackAsync(() => HandleAsync(channel, delivery, sub.Deliveries.Deadline));
            consumer.UnregisteredAsync += (_, args) => LostAsync(sub, ReceiverCause.ConsumerCancelled, args.ConsumerTags);
            consumer.ShutdownAsync += (_, _) => LostAsync(sub, ReceiverCause.ChannelShutdown);
            consumer.RegisteredAsync += (_, args) =>
            {
                lock (_state)
                {
                    if (sub == _current && !sub.Retiring && _stops == 0 && args.ConsumerTags.Length > 0)
                    {
                        var tag = args.ConsumerTags[0];
                        // The first consume-ok and a cancellation can be dispatched by different workers.
                        // The original confirmation can't prove a lost consumer was recovered.
                        var original = !sub.RegistrationSeen && (sub.Tag is null || sub.Tag == tag);
                        sub.RegistrationSeen = true;
                        if (original)
                        {
                            sub.Tag = tag;
                        }
                        else if (sub.Loss is not null && channel.IsOpen)
                        {
                            // The SDK recovered this consumer, possibly with a different tag.
                            sub.Tag = tag;
                            sub.Loss = null;
                            Transition(ReceiverState.Active);
                        }
                    }
                }
                return Task.CompletedTask;
            };

            var tag = await channel.BasicConsumeAsync(_queueName, autoAck: false, consumer, token);
            lock (_state)
            {
                sub.Tag ??= tag;
                if (_stops != 0 || sub.Loss is not null)
                {
                    return;
                }
                Transition(ReceiverState.Active);
            }
            RabbitMqLog.ReceivingStarted(_logger, _queueName);
        }
        catch
        {
            await RetireAsync(sub, false, CancellationToken.None);
            throw;
        }
    }

    private Task LostAsync(Subscription sub, ReceiverCause cause, string[]? cancelledTags = null)
    {
        lock (_state)
        {
            if (sub == _current && !sub.Retiring && _stops == 0 && sub.Loss is null &&
                (cancelledTags is null || sub.Tag is null || Array.IndexOf(cancelledTags, sub.Tag) >= 0))
            {
                Transition(ReceiverState.Recovering, cause);
                sub.Loss = new object();
                _ = RecoverAsync(sub, sub.Loss, _recovery!.Token);
            }
        }
        return Task.CompletedTask;
    }

    private async Task RecoverAsync(Subscription sub, object loss, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            // Give connection recovery a bounded opportunity to restore the original subscription.
            await _clock.Delay(TimeSpan.FromSeconds(6), token);
            for (var attempt = 0; ; attempt++)
            {
                await _lifecycle.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt == 0)
                    {
                        lock (_state)
                        {
                            if (sub != _current || sub.Loss != loss || sub.Retiring)
                            {
                                return;
                            }
                            sub.Retiring = true;
                        }
                        await RetireAsync(sub, false, token);
                    }

                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await SubscribeAsync(token);
                        return;
                    }
                    catch (Exception exception) when (!token.IsCancellationRequested && !_retirementFailed && attempt < 5)
                    {
                        RabbitMqLog.ReceiverRecoveryFailed(_logger, exception, _queueName, attempt + 1);
                    }
                }
                finally
                {
                    _lifecycle.Release();
                }

                var delay = (250 << attempt) + RandomNumberGenerator.GetInt32(250);
                await _clock.Delay(TimeSpan.FromMilliseconds(delay), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopping and deliberate pauses own the receiver until the next explicit start.
        }
        catch (Exception exception)
        {
            lock (_state)
            {
                if (!token.IsCancellationRequested && !_retirementFailed)
                {
                    Transition(ReceiverState.Faulted, ReceiverCause.RecoveryFailed);
                }
            }
            RabbitMqLog.ReceiverFaulted(_logger, exception, _queueName);
        }
    }

    /// <summary>Pause intake and drain the current consumer. StartAsync validates the route before resuming.</summary>
    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        HaltAsync(ReceiverCause.Pressure, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        HaltAsync(ReceiverCause.None, cancellationToken);

    private async Task HaltAsync(ReceiverCause cause, CancellationToken token, IChannel? origin = null, Task? settlement = null,
        TimeSpan? retryAfter = null)
    {
        Subscription? current;
        CancellationTokenSource? resume = null;
        Task enter;
        bool joinDrain;
        lock (_state)
        {
            // An explicit pause also takes ownership of an already paused receiver.
            if (origin is null || cause == ReceiverCause.InvalidHandler && origin == _current?.Channel && _pressureResume is not null)
            {
                _pressureResume?.Cancel();
                _pressureResume = null;
                if (cause == ReceiverCause.InvalidHandler && Snapshot.State == ReceiverState.Paused)
                    Transition(ReceiverState.Paused, cause);
            }
            if (origin is not null && origin != _current?.Channel) return;
            joinDrain = cause != ReceiverCause.None &&
                Snapshot.State is ReceiverState.Paused or ReceiverState.Stopped or ReceiverState.Stopping;
            // A second callback must never wait on its own retirement. An operator
            // pause, however, must wait for a pending automatic drain to finish.
            if (joinDrain && (origin is not null || _stops == 0))
                return;
            current = _current;
            enter = _lifecycle.WaitAsync();
            if (!joinDrain)
            {
                if (cause == ReceiverCause.Pressure && origin is not null)
                    _pressureResume = resume = new CancellationTokenSource();
                current?.Deliveries.StopAccepting();
                _stops++;
                Transition(cause == ReceiverCause.None ? ReceiverState.Stopping : ReceiverState.Paused, cause);
                _recovery?.Cancel();
            }
        }
        // A second stop can supply a deadline while the first is already draining.
        current?.Deliveries.RegisterDeadline(token);
        if (settlement is not null)
        {
            // A custom SynchronizationContext could otherwise run this detached
            // continuation on the callback's original context despite suppressed flow.
            await settlement.ConfigureAwait(false);
        }
        await enter;
        if (joinDrain)
        {
            _lifecycle.Release();
            return;
        }
        try
        {
            if (_current is { } sub)
            {
                if (current != sub)
                {
                    sub.Deliveries.RegisterDeadline(token);
                }
                await RetireAsync(sub, true, token);
                RabbitMqLog.ReceivingStopped(_logger, _queueName);
            }
        }
        catch (Exception exception) when (origin is not null)
        {
            RabbitMqLog.ReceiverFaulted(_logger, exception, _queueName);
        }
        finally
        {
            lock (_state)
            {
                _recovery?.Dispose();
                _recovery = null;
                _stops--;
                if (_retirementFailed)
                {
                    Transition(ReceiverState.Faulted, ReceiverCause.RetirementFailed);
                }
                else if (cause == ReceiverCause.None)
                {
                    Transition(ReceiverState.Stopped);
                }
            }
            _lifecycle.Release();
        }

        if (resume is not null)
        {
            // Give downstream capacity time to recover without sleeping under a delivery lock.
            try
            {
                var minimum = TimeSpan.FromSeconds(5);
                await _clock.Delay(retryAfter > minimum ? retryAfter.Value : minimum, resume.Token);
                await StartAsync(resume.Token, resume);
            }
            catch (OperationCanceledException) when (resume.IsCancellationRequested) { }
            catch (Exception exception)
            {
                RabbitMqLog.ReceiverFaulted(_logger, exception, _queueName);
            }
            finally
            {
                lock (_state)
                {
                    if (_pressureResume == resume) _pressureResume = null;
                }
                resume.Dispose();
            }
        }
    }

    private async Task RetireAsync(Subscription sub, bool cancel, CancellationToken token)
    {
        lock (_state)
        {
            sub.Retiring = true;
        }
        try
        {
            try
            {
                if (cancel && sub.Tag is not null && sub.Channel.IsOpen)
                {
                    await sub.Channel.BasicCancelAsync(sub.Tag, cancellationToken: token);
                }
            }
            finally
            {
                // Even a failed cancel leaves work in flight. Keep this channel and the deadline
                // registrations alive until its last callback exits, before allowing a new start.
                await sub.Deliveries.DrainAsync();
            }

            if (cancel && sub.Channel.IsOpen)
            {
                await sub.Channel.CloseAsync(token);
            }
        }
        finally
        {
            try
            {
                await sub.Channel.DisposeAsync();
            }
            catch
            {
                lock (_state)
                {
                    _retirementFailed = true;
                    Transition(ReceiverState.Faulted, ReceiverCause.RetirementFailed);
                }
                throw;
            }
            finally
            {
                lock (_state)
                {
                    _current = null;
                }
                sub.Deliveries.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_state)
        {
            _disposed = true;
        }
        await StopAsync();
    }
}
