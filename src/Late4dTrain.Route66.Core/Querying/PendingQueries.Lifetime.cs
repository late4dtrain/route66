using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Querying;

public partial class PendingQueries
{
    private readonly BrokerQueryOptions _limits;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<bool> _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _shutdown;
    private int _active;

    /// <summary>Cover admission, publication and reading with one optional monotonic deadline.</summary>
    public async Task<TResult> ExecuteAsync<TResult>(Type queryType, string system, string destination, TimeSpan replyTimeout,
        IMessageSerializer serializer, Func<Request, Task> publish, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        if (_stopping.IsCancellationRequested) throw new ObjectDisposedException(nameof(PendingQueries));
        var started = _clock.GetTimestamp();
        var active = Interlocked.Increment(ref _active);
        Task? drain = null;
        try
        {
            if (active > _limits.MaxPending) throw new BrokerOverloadedException("pending_queries");
            using var timer = _limits.TotalTimeout is { } duration ? _clock.CreateCancellationTokenSource(duration) : null;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(caller, _stopping.Token, timer?.Token ?? default);
            var request = new Request(this, queryType, system, destination, replyTimeout, serializer, started, wait.Token);
            // A caller must be able to leave even if an SDK ignores the token, blocks in a cancellation
            // callback or completes with an error after the caller's deadline.
            var operation = timer is null ? RunAsync() : Task.Run(RunAsync);
            string? errorType = null;
            try
            {
                TResult result;
                try
                {
                    result = await operation.WaitAsync(Timeout.InfiniteTimeSpan, _clock, wait.Token).ConfigureAwait(false);
                    request.CheckDeadline();
                }
                catch (Exception) when (wait.IsCancellationRequested)
                {
                    caller.ThrowIfCancellationRequested();
                    if (_stopping.IsCancellationRequested) throw new ObjectDisposedException(nameof(PendingQueries));
                    throw request.TimeoutError();
                }
                request.Answer!.LogSuccess();
                return result;
            }
            catch (Exception error)
            {
                errorType = error.GetType().FullName;
                throw;
            }
            finally
            {
                drain = request.Close(operation);
                // An abandoned publish or serializer can finish much later. Record the caller's
                // outcome once, after translating cancellation into the applicable timeout.
                request.Answer?.RecordDuration(errorType);
            }

            async Task<TResult> RunAsync()
            {
                request.CheckDeadline();
                await publish(request).ConfigureAwait(false);
                var remaining = request.TimeToLive;
                var answer = request.Answer ?? throw new InvalidOperationException("The publisher did not prepare the query request.");
                // Limit the actual timer too. Report the configured budget on timeout, even
                // when the reply timer wins the race with the total deadline.
                return await answer.ReadCoreAsync<TResult>(remaining, serializer, request.Token,
                    remaining < replyTimeout ? _limits.TotalTimeout : null).ConfigureAwait(false);
            }
        }
        finally
        {
            // Retain the slot until abandoned work actually stops. A hung SDK or serializer
            // must not create an unlimited backlog behind a sequence of short caller deadlines.
            if (drain is null) Release();
            else _ = ReleaseAfterAsync(drain);
        }
    }

    private async Task ReleaseAfterAsync(Task drain)
    {
        await drain.ConfigureAwait(false);
        Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _active) == 0 && _stopping.IsCancellationRequested) _drained.TrySetResult(true);
    }

    /// <summary>Stop admitting callers and retire the shared resource exactly once, even after a stuck publish.</summary>
    public Task ShutdownAsync(Func<CancellationToken, Task> retire)
    {
        lock (_stopping) return _shutdown ??= ShutdownCoreAsync(retire);
    }

    private async Task ShutdownCoreAsync(Func<CancellationToken, Task> retire)
    {
        _stopping.Cancel();
        using var timeout = _clock.CreateCancellationTokenSource(_limits.ShutdownTimeout);
        if (Volatile.Read(ref _active) == 0) _drained.TrySetResult(true);
        var deadline = timeout.Token;
        // Isolate synchronous SDK disposal as well as delayed asynchronous completion.
        var retirement = Task.WhenAll(_drained.Task, Task.Run(() => retire(deadline)));
        try
        {
            await retirement.WaitAsync(Timeout.InfiniteTimeSpan, _clock, deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _ = ObserveAsync(retirement);
        }
    }

    private static async Task ObserveAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { /* The original wait already ended. Observe any late error. */ }
    }

    /// <summary>Transport callback state. Prepare the envelope before publishing. Recheck TimeToLive at the broker handoff.</summary>
    public sealed class Request
    {
        private readonly PendingQueries _pending;
        private readonly Type _queryType;
        private readonly string _system;
        private readonly string _destination;
        private readonly TimeSpan _replyTimeout;
        private readonly IMessageSerializer _serializer;
        private readonly long _started;
        private readonly CancellationToken _wait;
        private readonly CancellationTokenSource _execution = new();
        private readonly MessageMetadata _metadata = MessageMetadata.ForNewMessage();
        private readonly CancellationTokenRegistration _relay;
        private Task? _cancellation;
        private bool _closed;

        internal Request(PendingQueries pending, Type queryType, string system, string destination, TimeSpan replyTimeout,
            IMessageSerializer serializer, long started, CancellationToken wait)
        {
            _pending = pending;
            _queryType = queryType;
            _system = system;
            _destination = destination;
            _replyTimeout = replyTimeout;
            _serializer = serializer;
            _started = started;
            _wait = wait;
            // Without a total timer, publication starts inline. It can wait synchronously for
            // cancellation before returning a task. Keep SDK callbacks off the signalling thread.
            if (pending._limits.TotalTimeout is null)
                _relay = wait.Register(() => { _cancellation = Task.Run(_execution.Cancel); });
        }

        public CancellationToken Token => _execution.Token;
        /// <summary>The caller, deadline or shutdown has ended the wait, even if SDK cancellation is still queued.</summary>
        public bool IsCancellationRequested => _wait.IsCancellationRequested;
        internal ExpectedAnswer? Answer { get; private set; }

        public TimeSpan TimeToLive
        {
            get
            {
                var remaining = CheckDeadline();
                return remaining < _replyTimeout ? remaining : _replyTimeout;
            }
        }

        internal QueryTimeoutException TimeoutError() =>
            new(_queryType, _metadata.MessageId, _destination, _pending._limits.TotalTimeout ?? _replyTimeout);

        internal TimeSpan CheckDeadline()
        {
            _wait.ThrowIfCancellationRequested();
            if (_pending._limits.TotalTimeout is not { } budget) return _replyTimeout;
            var remaining = budget - _pending._clock.GetElapsedTime(_started);
            return remaining > TimeSpan.Zero ? remaining : throw TimeoutError();
        }

        public async Task<MessageEnvelope> PrepareAsync<T>(MessageEnvelopeFactory factory, T message) where T : IMessage
        {
            CheckDeadline();
            var envelope = await factory.CreateAsync(message, _serializer, _metadata, Token).ConfigureAwait(false);
            lock (_execution)
            {
                CheckDeadline();
                if (_closed || Answer is not null) throw new InvalidOperationException("The query request is no longer open.");
                Answer = _pending.Expect(envelope, _queryType, _system, _destination);
            }
            return envelope;
        }

        internal Task? Close(Task operation)
        {
            _relay.Dispose();
            lock (_execution)
            {
                _closed = true;
                Answer?.Dispose();
            }
            if (operation.IsCompleted && _cancellation is null)
            {
                _ = operation.Exception;
                _execution.Dispose();
                return null;
            }
            return CancelAndDrainAsync(operation);
        }

        private async Task CancelAndDrainAsync(Task operation)
        {
            await ObserveAsync(Task.WhenAll(operation, _cancellation ?? Task.Run(_execution.Cancel))).ConfigureAwait(false);
            _execution.Dispose();
        }
    }
}
