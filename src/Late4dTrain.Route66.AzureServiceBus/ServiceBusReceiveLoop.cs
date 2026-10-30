using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.AzureServiceBus;

// Receives from one queue or subscription and settles each message by what happened to it: completed when handled,
// dead-lettered when it can never be handled, and abandoned for redelivery when a handler throws. Service Bus moves a
// message to the dead-letter queue itself once it has been delivered MaxDeliveryCount times.
public class ServiceBusReceiveLoop : IAsyncDisposable
{
    // The dead-letter reason Route66 gives a message it rejects; the description says why.
    public const string RejectedDeadLetterReason = "Route66.Rejected";

    private readonly ServiceBusProcessor _processor;
    private readonly ReceivedMessageProcessor _messages;
    private readonly ILogger _logger;

    public ServiceBusReceiveLoop(ServiceBusProcessor processor, ReceivedMessageProcessor messages, ILogger logger)
    {
        _processor = processor;
        _messages = messages;
        _logger = logger;
        _processor.ProcessMessageAsync += HandleAsync;
        _processor.ProcessErrorAsync += HandleErrorAsync;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        return _processor.StartProcessingAsync(cancellationToken);
    }

    // Waits for the messages being handled to finish.
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        return _processor.StopProcessingAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return _processor.DisposeAsync();
    }

    internal async Task HandleAsync(ProcessMessageEventArgs args)
    {
        var message = args.Message;
        var envelope = ServiceBusMessageReader.TryRead(message, out var unreadableReason);

        ReceiveResult result;
        try
        {
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : await _messages.ProcessAsync(envelope, args.CancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Handling message {MessageId} from {EntityPath} failed; it will be delivered again.", message.MessageId, _processor.EntityPath);
            await args.AbandonMessageAsync(message, cancellationToken: args.CancellationToken);
            return;
        }

        if (result.IsHandled)
        {
            await args.CompleteMessageAsync(message, args.CancellationToken);
            return;
        }

        _logger.LogWarning("Dead-lettering message {MessageId} from {EntityPath}: {Reason}", message.MessageId, _processor.EntityPath, result.RejectionReason);
        await args.DeadLetterMessageAsync(message, RejectedDeadLetterReason, result.RejectionReason, args.CancellationToken);
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        _logger.LogError(args.Exception, "Receiving from {EntityPath} failed ({ErrorSource}).", args.EntityPath, args.ErrorSource);
        return Task.CompletedTask;
    }
}
