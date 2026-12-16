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
// message to the dead-letter queue itself once it has been delivered MaxDeliveryCount times. A query is answered to its
// ReplyTo and ReplyToSessionId before it is completed.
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
    private readonly Func<string, ServiceBusSender>? _answerSenders;

    // answerSenders returns a sender for the queue a query's answer goes to; without it, answers can't be sent.
    public ServiceBusReceiveLoop(
        ServiceBusProcessor processor,
        ReceivedMessageProcessor messages,
        ILogger logger,
        Route66Metrics? metrics = null,
        Func<string, ServiceBusSender>? answerSenders = null)
    {
        _processor = processor;
        _messages = messages;
        _logger = logger;
        _metrics = metrics ?? Route66Metrics.Shared;
        _answerSenders = answerSenders;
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
        // DeliveryCount throws if the incoming AMQP header omits the count.
        if (message.GetRawAmqpMessage().Header.DeliveryCount.HasValue)
        {
            telemetry.SetTag(ServiceBusTelemetry.DeliveryCountTag, message.DeliveryCount);
        }

        telemetry.SetTag(ServiceBusTelemetry.EnqueuedTimeTag, message.EnqueuedTime.ToUnixTimeSeconds());

        ReceiveResult result;
        try
        {
            result = envelope is null
                ? ReceiveResult.Rejected(unreadableReason!)
                : await _messages.ProcessAsync(envelope, args.CancellationToken);

            if (result.Answer is not null)
            {
                try
                {
                    await SendAnswerAsync(message, result, args.CancellationToken);
                }
                catch (Exception exception) when (!result.IsHandled)
                {
                    // A failed reply must not turn a permanent rejection into a retry.
                    ServiceBusLog.RejectionReplyFailed(_logger, exception, message.MessageId, _processor.EntityPath);
                }
            }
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

    // A query without a ReplyTo has nowhere to send its answer. A rejected message may be a query too: if it has a
    // ReplyTo, its sender gets the failure instead of waiting until it times out. The answer lives as long as the query.
    private async Task SendAnswerAsync(ServiceBusReceivedMessage query, ReceiveResult result, CancellationToken cancellationToken)
    {
        var answer = result.Answer!;
        if (string.IsNullOrEmpty(query.ReplyTo) || _answerSenders is null)
        {
            if (result.IsHandled)
            {
                ServiceBusLog.AnswerNotSent(_logger, query.MessageId, _processor.EntityPath);
            }

            return;
        }

        var sender = _answerSenders(query.ReplyTo);
        await MessageSendTelemetry.RecordAsync(_metrics, ServiceBusTelemetry.MessagingSystem, "send", query.ReplyTo, async telemetry =>
        {
            telemetry.SetMessage(answer);
            var answerMessage = ServiceBusMessageFactory.Create(answer);
            answerMessage.SessionId = query.ReplyToSessionId;
            if (query.TimeToLive < TimeSpan.MaxValue)
            {
                answerMessage.TimeToLive = query.TimeToLive;
            }

            await sender.SendMessageAsync(answerMessage, cancellationToken);
            ServiceBusLog.AnswerSent(_logger, answer.CausationId!, _processor.EntityPath, query.ReplyTo, query.ReplyToSessionId);
        });
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        ServiceBusLog.ReceivingFailed(_logger, args.Exception, args.EntityPath, args.ErrorSource.ToString());
        return Task.CompletedTask;
    }
}
