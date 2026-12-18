using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Operations;

public enum Availability { Unavailable, Available, Stale }
public enum ComponentStatus { Unknown, Healthy, Degraded, Unhealthy }
public enum ComponentKind { Receiver, Worker, Work, Broker }

/// <summary>Independent external observation. A missing dimension has no measurement.</summary>
public sealed class BrokerSample
{
    public BrokerSample(long? backlog, long? deadLetters)
    {
        if (backlog is < 0) throw new ArgumentOutOfRangeException(nameof(backlog));
        if (deadLetters is < 0) throw new ArgumentOutOfRangeException(nameof(deadLetters));
        Backlog = backlog;
        DeadLetters = deadLetters;
    }

    public long? Backlog { get; }
    public long? DeadLetters { get; }
}

public interface IOperationsMonitor
{
    Observation? Get(string alias);
    IReadOnlyList<Observation> Read();
}

/// <summary>Sanitised local view. No broker addresses, payloads, credentials or error text.</summary>
public sealed class Observation
{
    internal Observation(Source source, Availability availability, ComponentStatus status, string reason,
        DateTimeOffset? observedAt, DateTimeOffset changedAt, Sample? sample)
    {
        Alias = source.Alias;
        Owner = source.Owner;
        Endpoint = source.Endpoint;
        Kind = source.Kind;
        Required = source.Required;
        Availability = availability;
        Status = status;
        Reason = reason;
        ObservedAt = observedAt;
        ChangedAt = changedAt;
        if (availability != Availability.Available) return;
        State = sample?.Receiver?.State;
        Cause = sample?.Receiver?.Cause;
        ReceivePath = sample?.ReceivePath;
        ActiveCallbacks = sample?.ActiveCallbacks;
        Worker = sample?.Worker;
        Work = sample?.Work;
        Broker = sample?.Broker;
    }

    public string Alias { get; }
    public string Owner { get; }
    public string? Endpoint { get; }
    public ComponentKind Kind { get; }
    public bool Required { get; }
    public Availability Availability { get; }
    public ComponentStatus Status { get; }
    public string Reason { get; }
    public DateTimeOffset? ObservedAt { get; }
    public DateTimeOffset ChangedAt { get; }
    public ReceiverState? State { get; }
    public ReceiverCause? Cause { get; }
    public ReceivePathSnapshot? ReceivePath { get; }
    public int? ActiveCallbacks { get; }
    public WorkerSample? Worker { get; }
    public WorkSample? Work { get; }
    public BrokerSample? Broker { get; }
}

internal sealed class Sample
{
    public ReceiverSnapshot? Receiver { get; set; }
    public ReceivePathSnapshot? ReceivePath { get; set; }
    public int? ActiveCallbacks { get; set; }
    public WorkerSample? Worker { get; set; }
    public TimeSpan WorkerInterval { get; set; }
    public WorkSample? Work { get; set; }
    public BrokerSample? Broker { get; set; }
}
