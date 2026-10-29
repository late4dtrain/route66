namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public sealed class MessageInterceptedException : Exception
{
    public MessageInterceptedException(object? interceptedMessage)
        : base("The message was intercepted before it was sent.")
    {
        InterceptedMessage = interceptedMessage;
    }

    public object? InterceptedMessage { get; }
}
