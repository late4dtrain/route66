using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Records how a receive loop settles each message instead of telling Service Bus. ServiceBusReceiver supports this kind
// of subclass for testing.
public sealed class RecordingServiceBusReceiver : ServiceBusReceiver
{
    public List<string> Settlements { get; } = new();
    public string? DeadLetterReason { get; private set; }
    public string? DeadLetterDescription { get; private set; }

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        Settlements.Add("completed");
        return Task.CompletedTask;
    }

    public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default)
    {
        Settlements.Add("abandoned");
        return Task.CompletedTask;
    }

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        Settlements.Add("dead-lettered");
        DeadLetterReason = deadLetterReason;
        DeadLetterDescription = deadLetterErrorDescription;
        return Task.CompletedTask;
    }
}
