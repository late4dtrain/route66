using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.InProcess;

// Holds scheduled in-process messages in memory and dispatches each one when its time comes. Nothing is persisted:
// messages still waiting when the container is disposed are dropped. Nobody awaits a scheduled dispatch, so a
// handler's exception is logged instead of thrown.
public class InProcessScheduler : IAsyncDisposable, IDisposable
{
    // Timers can't wait longer than about 49 days at a time, so longer delays wait in steps.
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(30);

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<InProcessScheduler> _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, ScheduledDispatch> _scheduledDispatches = new();
    private int _droppedCount;
    private int _disposed;

    public InProcessScheduler(TimeProvider timeProvider, ILogger<InProcessScheduler> logger)
    {
        _timeProvider = timeProvider;
        _logger = logger;
    }

    // Returns the id that Cancel takes. dispatch receives a token that is cancelled when the application shuts down.
    public string Schedule(DateTimeOffset deliverAt, Type messageType, Func<CancellationToken, Task> dispatch)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(InProcessScheduler));
        }

        var id = Guid.NewGuid().ToString();
        var scheduledDispatch = new ScheduledDispatch(messageType, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));

        // Added before it starts, so it can be cancelled straight away and removes itself when it finishes.
        _scheduledDispatches[id] = scheduledDispatch;
        InProcessLog.MessageScheduled(_logger, messageType.FullName, deliverAt, id);

        // A message that is already due still runs in the background, like any other scheduled message. Otherwise the
        // first timer starts before this returns, so it can't miss a clock that moves on straight afterwards.
        if (deliverAt <= _timeProvider.GetUtcNow())
        {
            _ = Task.Run(() => RunAsync(id, scheduledDispatch, deliverAt, dispatch));
        }
        else
        {
            _ = RunAsync(id, scheduledDispatch, deliverAt, dispatch);
        }

        return id;
    }

    // True if the message was withdrawn before its handlers started. False if it has started or finished, was already
    // cancelled, or the id isn't one of this scheduler's messages of that type.
    public bool Cancel(string id, Type messageType)
    {
        if (!_scheduledDispatches.TryGetValue(id, out var scheduledDispatch)
            || scheduledDispatch.MessageType != messageType
            || !scheduledDispatch.TryCancel())
        {
            return false;
        }

        InProcessLog.ScheduledMessageCancelled(_logger, messageType.FullName, id);
        return true;
    }

    // Drops the messages still waiting and waits for the dispatches already running, which see their token cancelled.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // _shutdown isn't disposed: a message scheduled while this runs may still link to its token.
        _shutdown.Cancel();
        await Task.WhenAll(_scheduledDispatches.Values.Select(scheduledDispatch => scheduledDispatch.Completion)).ConfigureAwait(false);

        if (_droppedCount > 0)
        {
            InProcessLog.ScheduledMessagesDropped(_logger, _droppedCount);
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task RunAsync(string id, ScheduledDispatch scheduledDispatch, DateTimeOffset deliverAt, Func<CancellationToken, Task> dispatch)
    {
        try
        {
            if (!await WaitUntilDueAsync(deliverAt, scheduledDispatch).ConfigureAwait(false) || !scheduledDispatch.TryStart())
            {
                return;
            }

            try
            {
                await dispatch(_shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                InProcessLog.ScheduledMessageFailed(_logger, exception, scheduledDispatch.MessageType.FullName, id);
            }
        }
        finally
        {
            _scheduledDispatches.TryRemove(id, out _);
            scheduledDispatch.Finish();
        }
    }

    // False when the wait was cancelled, by Cancel or by shutdown.
    private async Task<bool> WaitUntilDueAsync(DateTimeOffset deliverAt, ScheduledDispatch scheduledDispatch)
    {
        try
        {
            var remaining = deliverAt - _timeProvider.GetUtcNow();
            while (remaining > TimeSpan.Zero)
            {
                await _timeProvider
                    .Delay(remaining < MaxTimerDelay ? remaining : MaxTimerDelay, scheduledDispatch.Cancellation.Token)
                    .ConfigureAwait(false);
                remaining = deliverAt - _timeProvider.GetUtcNow();
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            if (!scheduledDispatch.IsCancelled)
            {
                Interlocked.Increment(ref _droppedCount);
            }

            return false;
        }
    }

    // A scheduled message is either cancelled or started, never both: whichever happens first wins.
    private sealed class ScheduledDispatch
    {
        private const int Waiting = 0;
        private const int Started = 1;
        private const int Cancelled = 2;

        private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state;

        public ScheduledDispatch(Type messageType, CancellationTokenSource cancellation)
        {
            MessageType = messageType;
            Cancellation = cancellation;
        }

        public Type MessageType { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task Completion => _finished.Task;
        public bool IsCancelled => Volatile.Read(ref _state) == Cancelled;

        public bool TryStart()
        {
            return Interlocked.CompareExchange(ref _state, Started, Waiting) == Waiting;
        }

        public bool TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Waiting) != Waiting)
            {
                return false;
            }

            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It finished waiting in the meantime; TryStart will fail, so it still won't run.
            }

            return true;
        }

        public void Finish()
        {
            Cancellation.Dispose();
            _finished.TrySetResult(true);
        }
    }
}
