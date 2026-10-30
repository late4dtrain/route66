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
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private bool _started;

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
        if (_started)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (!_started)
            {
                await _processor.StartProcessingAsync(cancellationToken);
                _started = true;
                ServiceBusLog.ReceivingAnswersStarted(_logger, QueueName, SessionId);
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        return _processor.DisposeAsync();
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
