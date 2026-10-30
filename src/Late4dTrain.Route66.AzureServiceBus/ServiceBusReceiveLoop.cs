using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Diagnostics;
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
    private readonly Route66Metrics _metrics;
    private readonly string _destinationName;
    private readonly string? _subscriptionName;

    public ServiceBusReceiveLoop(ServiceBusProcessor processor, ReceivedMessageProcessor messages, ILogger logger, Route66Metrics? metrics = null)
    {
        _processor = processor;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
        (_destinationName, _subscriptionName) = ServiceBusTelemetry.SplitEntityPath(processor.EntityPath);
        _processor.ProcessMessageAsync += HandleAsync;
        _processor.ProcessErrorAsync += HandleErrorAsync;
    }

    // "{queue}" or "{topic}/Subscriptions/{subscription}".
    internal string EntityPath => _processor.EntityPath;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _processor.StartProcessingAsync(cancellationToken);
        ServiceBusLog.ReceivingStarted(_logger, _processor.EntityPath);
    }

    // Waits for the messages being handled to finish.
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _processor.StopProcessingAsync(cancellationToken);
        ServiceBusLog.ReceivingStopped(_logger, _processor.EntityPath);
    }

    public ValueTask DisposeAsync()
    {
        return _processor.DisposeAsync();
    }

    internal async Task HandleAsync(ProcessMessageEventArgs args)
    {
        var message = args.Message;
        var envelope = ServiceBusMessageReader.TryRead(message, out var unreadableReason);
        using var telemetry = MessageProcessTelemetry.Start(_metrics, ServiceBusTelemetry.MessagingSystem, _destinationName, _subscriptionName, envelope);
        telemetry.SetTag(ServiceBusTelemetry.DeliveryCountTag, message.DeliveryCount);
        telemetry.SetTag(ServiceBusTelemetry.EnqueuedTimeTag, message.EnqueuedTime.ToUnixTimeSeconds());

        ReceiveResult result;
        try
        {
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : await _messages.ProcessAsync(envelope, args.CancellationToken);
        }
        catch (Exception exception)
        {
            telemetry.Failed(exception);
            ServiceBusLog.MessageHandlingFailed(_logger, exception, message.MessageId, _processor.EntityPath);
            await args.AbandonMessageAsync(message, cancellationToken: args.CancellationToken);
            return;
        }

        if (result.IsHandled)
        {
            await args.CompleteMessageAsync(message, args.CancellationToken);
            return;
        }

        telemetry.Rejected(result.RejectionReason!);
        ServiceBusLog.MessageDeadLettered(_logger, message.MessageId, _processor.EntityPath, result.RejectionReason);
        await args.DeadLetterMessageAsync(message, RejectedDeadLetterReason, result.RejectionReason, args.CancellationToken);
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        ServiceBusLog.ReceivingFailed(_logger, args.Exception, args.EntityPath, args.ErrorSource.ToString());
        return Task.CompletedTask;
    }
}
