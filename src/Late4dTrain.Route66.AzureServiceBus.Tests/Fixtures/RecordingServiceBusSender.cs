using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Records what a transport hands to Service Bus instead of sending it. ServiceBusSender supports this kind of subclass for testing.
public sealed class RecordingServiceBusSender : ServiceBusSender
{
    private readonly string _entityPath;
    private long _nextSequenceNumber = 1000;

    public RecordingServiceBusSender(string entityPath = "route66-tests")
    {
        _entityPath = entityPath;
    }

    public override string EntityPath => _entityPath;

    public ConcurrentQueue<ServiceBusMessage> SentMessages { get; } = new();
    public List<(ServiceBusMessage Message, DateTimeOffset ScheduledEnqueueTime, long SequenceNumber)> ScheduledMessages { get; } = new();
    public List<long> CancelledSequenceNumbers { get; } = new();

    // Behaves like Service Bus once a scheduled message has been enqueued or cancelled.
    public bool ScheduledMessagesAreGone { get; set; }

    // Thrown by every send instead of recording it, as when the namespace can't be reached.
    public Exception? FailWith { get; set; }

    public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }

        SentMessages.Enqueue(message);
        return Task.CompletedTask;
    }

    public override Task<long> ScheduleMessageAsync(ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
    {
        var sequenceNumber = _nextSequenceNumber++;
        ScheduledMessages.Add((message, scheduledEnqueueTime, sequenceNumber));
        return Task.FromResult(sequenceNumber);
    }

    public override Task CancelScheduledMessageAsync(long sequenceNumber, CancellationToken cancellationToken = default)
    {
        CancelledSequenceNumbers.Add(sequenceNumber);
        if (ScheduledMessagesAreGone)
        {
            throw new ServiceBusException("Messages not found.", ServiceBusFailureReason.MessageNotFound);
        }

        return Task.CompletedTask;
    }
}
