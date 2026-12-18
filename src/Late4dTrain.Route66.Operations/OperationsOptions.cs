using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Receiving;

namespace Late4dTrain.Route66.Operations;

/// <summary>Only explicitly selected components are observed. Registration takes a copy.</summary>
public sealed class OperationsOptions
{
    private readonly List<Source> _sources = new();
    private readonly string _owner;

    internal OperationsOptions(string owner) => _owner = Label(owner);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RecoveryGrace { get; set; } = TimeSpan.FromSeconds(30);
    public int ReceiveFailureThreshold { get; set; } = 3;
    public TimeSpan ReceiveFailureDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromSeconds(45);
    public double JitterFraction { get; set; } = 0.1;

    public void Receiver(string alias, string endpointId, bool required = true) =>
        Add(alias, ComponentKind.Receiver, required, EventEndpoint.ValidateName(endpointId), endpointId);

    /// <summary>Match an unnamed receiver's physical address locally. Export only the alias.</summary>
    public void UnnamedReceiver(string alias, string physicalEndpoint, bool required = true) =>
        Add(alias, ComponentKind.Receiver, required, physicalEndpoint, null);

    public void Worker(string alias, string kind, bool required = true) =>
        Add(alias, ComponentKind.Worker, required, Label(kind), null);

    public void Work(string alias, string kind, bool required = false, TimeSpan? dueWarning = null) =>
        Add(alias, ComponentKind.Work, required, Label(kind), null, warning: dueWarning);

    /// <summary>Opt into a host-provided read-only exporter. No broker administration is required by the runtime.</summary>
    public void Broker(string alias, Func<CancellationToken, Task<BrokerSample?>> observe, bool required = false) =>
        Add(alias, ComponentKind.Broker, required, alias, null, observe ?? throw new ArgumentNullException(nameof(observe)));

    private void Add(string alias, ComponentKind kind, bool required, string selector, string? endpoint,
        Func<CancellationToken, Task<BrokerSample?>>? broker = null, TimeSpan? warning = null)
    {
        if (string.IsNullOrWhiteSpace(selector)) throw new ArgumentException("Specify a source.", nameof(selector));
        if (warning.HasValue && warning <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(warning));
        if (_sources.Count >= 128 || _sources.Any(s => s.Alias == alias ||
            s.Kind == kind && s.Selector == selector && s.Endpoint == endpoint))
            throw new InvalidOperationException("Use a unique alias and one registration per source, up to 128 per host.");
        _sources.Add(new Source(_owner, Label(alias), kind, required, selector, endpoint, broker, warning));
    }

    internal OperationsOptions Snapshot()
    {
        if (ReceiveFailureThreshold < 2) throw new ArgumentOutOfRangeException(nameof(ReceiveFailureThreshold));
        if (ReceiveFailureDuration < TimeSpan.Zero || ReceiveFailureDuration > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(ReceiveFailureDuration));
        if (JitterFraction < 0 || JitterFraction > 0.5 || double.IsNaN(JitterFraction))
            throw new ArgumentOutOfRangeException(nameof(JitterFraction));
        if (PollInterval < TimeSpan.FromMilliseconds(100) || PollInterval > TimeSpan.FromDays(1) ||
            ProbeTimeout <= TimeSpan.Zero || ProbeTimeout > PollInterval ||
            StartupTimeout < ProbeTimeout || RecoveryGrace < TimeSpan.Zero ||
            StaleAfter <= TimeSpan.FromTicks((long)(PollInterval.Ticks * (1 + JitterFraction))) + ProbeTimeout)
            throw new ArgumentException("Allow at least one probe at startup and a complete jittered interval plus timeout before expiry.");
        var copy = new OperationsOptions(_owner)
        {
            PollInterval = PollInterval,
            ProbeTimeout = ProbeTimeout,
            StartupTimeout = StartupTimeout,
            RecoveryGrace = RecoveryGrace,
            ReceiveFailureThreshold = ReceiveFailureThreshold,
            ReceiveFailureDuration = ReceiveFailureDuration,
            StaleAfter = StaleAfter,
            JitterFraction = JitterFraction
        };
        copy._sources.AddRange(_sources);
        return copy;
    }

    internal IReadOnlyList<Source> Sources => _sources;

    private static string Label(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 ||
            value.Any(c => c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.')))
            throw new ArgumentException("Use 1 to 64 ASCII letters, digits, dots, underscores or hyphens.", nameof(value));
        return value;
    }
}

internal sealed class Source
{
    internal Source(string owner, string alias, ComponentKind kind, bool required, string selector, string? endpoint,
        Func<CancellationToken, Task<BrokerSample?>>? broker, TimeSpan? warning)
    {
        Owner = owner;
        Alias = alias;
        Kind = kind;
        Required = required;
        Selector = selector;
        Endpoint = endpoint;
        Broker = broker;
        Warning = warning;
    }

    internal string Owner { get; }
    internal string Alias { get; }
    internal ComponentKind Kind { get; }
    internal bool Required { get; }
    internal string Selector { get; }
    internal string? Endpoint { get; }
    internal Func<CancellationToken, Task<BrokerSample?>>? Broker { get; }
    internal TimeSpan? Warning { get; }
}
