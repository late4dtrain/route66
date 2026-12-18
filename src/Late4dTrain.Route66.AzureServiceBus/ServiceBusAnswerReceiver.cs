using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.AzureServiceBus;

// Where an application gets the answers to the queries it sends over Service Bus: its own session of an answer queue,
// a session-enabled queue that every instance of the application can share, each under a session id of its own. Each
// query names the queue and the session as its ReplyTo and ReplyToSessionId, and the answering application sends the
// answer there. Started on the first query; from then on it holds the session, and receives in ReceiveAndDelete mode,
// since an answer nobody is waiting for is of no use to anyone.
public class ServiceBusAnswerReceiver : IAsyncDisposable
{
    private readonly ServiceBusSessionProcessor _processor;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _startup;
    private volatile bool _stopped;

    // processor receives sessionId alone from the answer queue: see ServiceBusSessionProcessorOptions.SessionIds.
    public ServiceBusAnswerReceiver(ServiceBusSessionProcessor processor, string sessionId, PendingQueries pending, ILogger? logger = null)
    {
        _processor = processor;
        SessionId = sessionId;
        Pending = pending;
        _logger = logger ?? NullLogger.Instance;
        _processor.ProcessMessageAsync += HandleAsync;
        _processor.ProcessErrorAsync += HandleErrorAsync;
    }

    public string QueueName => _processor.EntityPath;
    public string SessionId { get; }
    public PendingQueries Pending { get; }

    public async Task EnsureStartedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task startup;
        TaskCompletionSource<bool>? starter = null;
        lock (_sync)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(ServiceBusAnswerReceiver));
            if (_startup is null || _startup.IsFaulted || _startup.IsCanceled)
            {
                starter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _startup = starter.Task;
                // All callers may leave before a failed startup finishes. The next query can try again.
                _ = _startup.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            startup = _startup;
        }
        if (starter is not null)
        {
            // Startup belongs to the receiver. Even a synchronous SDK stall before it returns a task
            // must leave the first caller free to cancel its own wait.
            using var flow = ExecutionContext.IsFlowSuppressed() ? (AsyncFlowControl?)null : ExecutionContext.SuppressFlow();
            _ = Task.Run(() => StartAsync(starter));
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            await startup.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ObjectDisposedException(nameof(ServiceBusAnswerReceiver));
        }
    }

    private async Task StartAsync(TaskCompletionSource<bool> startup)
    {
        try
        {
            if (_stopped) throw new ObjectDisposedException(nameof(ServiceBusAnswerReceiver));
            await _processor.StartProcessingAsync(_shutdown.Token).ConfigureAwait(false);
            if (!_stopped) ServiceBusLog.ReceivingAnswersStarted(_logger, QueueName, SessionId);
            startup.TrySetResult(true);
        }
        catch (Exception error)
        {
            startup.TrySetException(error);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stopped = true;
        return new ValueTask(Pending.ShutdownAsync(RetireAsync));
    }

    private async Task RetireAsync(CancellationToken deadline)
    {
        Task? startup;
        lock (_sync) startup = _startup;

        var cancel = Task.Run(_shutdown.Cancel);
        if (startup is not null)
        {
            try { await startup.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, deadline).ConfigureAwait(false); }
            catch (Exception) { /* Startup failures belong to the callers, teardown must still run. */ }
        }
        try { await _processor.DisposeAsync().ConfigureAwait(false); }
        finally { await cancel.ConfigureAwait(false); }
    }

    internal Task HandleAsync(ProcessSessionMessageEventArgs args)
    {
        var answer = ServiceBusMessageReader.TryRead(args.Message, out var unreadableReason);
        if (answer is null)
        {
            ServiceBusLog.UnreadableAnswer(_logger, args.Message.MessageId, QueueName, unreadableReason);
            return Task.CompletedTask;
        }

        Pending.TryAnswer(answer);
        return Task.CompletedTask;
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        ServiceBusLog.ReceivingFailed(_logger, args.Exception, args.EntityPath, args.ErrorSource.ToString());
        return Task.CompletedTask;
    }
}
