using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Logging.Abstractions;

// Inject at the SDK boundary. The receive loop, dispatch, polling, readiness and meter
// come from the candidate packages. The local simulator is exercised in the TRX lane.
internal sealed class Processor : ServiceBusProcessor
{
    private bool _running;
    public override string EntityPath => "certification";
    public override bool AutoCompleteMessages => false;
    public override bool IsProcessing => _running;

    public IReceiverProbe CreateReceiver(IServiceProvider services)
    {
        var messages = new ReceivedMessageProcessor(new Dictionary<string, Type> { ["notice"] = typeof(Notice) },
            new SystemTextJsonMessageSerializer(), services.GetRequiredService<HandlerRunner>());
        return new ServiceBusReceiveLoop(this, messages, NullLogger.Instance,
            services.GetRequiredService<Route66Metrics>());
    }

    public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
    {
        _running = true;
        return Task.CompletedTask;
    }

    public override Task StopProcessingAsync(CancellationToken cancellationToken = default)
    {
        _running = false;
        return Task.CompletedTask;
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task FailAsync() => OnProcessErrorAsync(new ProcessErrorEventArgs(new IOException(),
        ServiceBusErrorSource.Receive, "local", EntityPath, "certification", default));

    public async Task RecoverAsync()
    {
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"),
            messageId: Guid.NewGuid().ToString(), properties: new Dictionary<string, object> { ["cloudEvents_type"] = "notice" });
        var receiver = new Receiver();
        await OnProcessMessageAsync(new ProcessMessageEventArgs(message, receiver, default));
        if (receiver.Completed != 1) throw new InvalidOperationException();
    }

    private sealed class Receiver : ServiceBusReceiver
    {
        public int Completed { get; private set; }

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            Completed++;
            return Task.CompletedTask;
        }
    }
}

internal sealed record Notice : IEvent;

internal sealed class Handler : IEventHandler<Notice>
{
    public int Calls { get; private set; }

    public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.CompletedTask;
    }
}
