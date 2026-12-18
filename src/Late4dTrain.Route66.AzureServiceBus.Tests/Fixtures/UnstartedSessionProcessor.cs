using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// A real session processor, whose handlers can be added, that records being started instead of reaching the namespace.
// ServiceBusSessionProcessor supports this kind of subclass for testing.
public sealed class UnstartedSessionProcessor : ServiceBusSessionProcessor
{
    public UnstartedSessionProcessor(ServiceBusClient client, string queueName)
        : base(client, queueName, new ServiceBusSessionProcessorOptions())
    {
    }

    public int StartCount { get; private set; }
    public TaskCompletionSource StartRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // While set, starting waits for it, as starting a real processor takes a while.
    public TaskCompletionSource? StartHeldUntil { get; set; }
    public ManualResetEventSlim? BeforeReturningStartupTask { get; set; }

    public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
    {
        StartCount++;
        StartRequested.TrySetResult();
        BeforeReturningStartupTask?.Wait();
        return StartHeldUntil?.Task ?? Task.CompletedTask;
    }

    public override async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await base.CloseAsync(cancellationToken);
        Closed.TrySetResult();
    }
}

// What an answer receiver's handler is given; it receives in ReceiveAndDelete mode, so it never settles anything.
public sealed class UnusedSessionReceiver : ServiceBusSessionReceiver
{
}
