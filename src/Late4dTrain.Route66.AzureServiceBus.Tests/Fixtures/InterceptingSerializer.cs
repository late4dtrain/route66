using Late4dTrain.Route66.Abstractions.Serializer;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// Stops a send at serialization, before anything reaches the network, and reports which message the transport was sending.
public sealed class InterceptingSerializer : IMessageSerializer
{
    public string ContentType => "application/json";

    public Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
    {
        throw new MessageInterceptedException(message);
    }

    public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("This serializer only intercepts sends.");
    }
}
