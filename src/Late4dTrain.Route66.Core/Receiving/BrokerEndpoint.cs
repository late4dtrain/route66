using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Receiving;

/// <summary>A logical consumer and its stable transport binding. Never include credentials in either value.</summary>
public sealed class BrokerEndpoint
{
    public BrokerEndpoint(string id, string binding, ReceivedMessageProcessor processor)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl) || id != id.Trim() ||
            !DeliveryIdentity.IsUnicode(id))
        {
            throw new ArgumentException("Supply a stable endpoint ID of 1 to 128 characters.", nameof(id));
        }
        if (string.IsNullOrWhiteSpace(binding) || binding.Length > 1024 || binding.Any(char.IsControl) ||
            !DeliveryIdentity.IsUnicode(binding))
        {
            throw new ArgumentException("Supply a stable transport binding.", nameof(binding));
        }
        Id = id;
        Binding = binding;
        Processor = processor ?? throw new ArgumentNullException(nameof(processor));
        if (processor.Endpoint is not null && processor.Endpoint != id)
            throw new ArgumentException("The receiver and recovery endpoint must use the same name.", nameof(id));
    }

    public string Id { get; }
    public string Binding { get; }
    public ReceivedMessageProcessor Processor { get; }
}

/// <summary>The broker retains settlement responsibility. A failed handoff must leave the source recoverable.</summary>
public interface IBrokerRecovery
{
    Task<ReceiveResult> ProcessAsync(BrokerEndpoint endpoint, MessageEnvelope envelope, CancellationToken token);
    Task ImportAsync(BrokerEndpoint endpoint, MessageEnvelope? envelope, string opaqueReference, ReadOnlyMemory<byte> body, CancellationToken token);
}

/// <summary>Request delayed delivery instead of running another immediate attempt.</summary>
public sealed class DeferDeliveryException : Exception
{
    public DeferDeliveryException(string reasonCode) : base("The handler requested delayed delivery.")
    {
        if (string.IsNullOrWhiteSpace(reasonCode) || reasonCode.Length > 64 || reasonCode.Any(char.IsControl))
        {
            throw new ArgumentException("Supply a bounded reason code.", nameof(reasonCode));
        }
        ReasonCode = reasonCode;
    }

    public string ReasonCode { get; }
    public static bool IsSupported => DeliveryInfo.Current?.Metadata.CanDefer == true;
}

/// <summary>An opted-in handler exhausted local retry. Its handler scope has already been disposed.</summary>
public sealed class RetryableDeliveryException : Exception
{
    internal RetryableDeliveryException(Exception failure) : base("Handler delivery failed.", failure)
        => ReasonCode = (failure as DeferDeliveryException)?.ReasonCode ?? "handler_failure";

    public string ReasonCode { get; }
}
