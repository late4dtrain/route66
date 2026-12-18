using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Sagas;

// Settings every saga shares, from Route66SagaOptions.
internal class SagaSettings
{
    internal static readonly TimeSpan DefaultResendInterval = TimeSpan.FromSeconds(30);

    public SagaSettings(int handledMessageIdsToKeep, string source, IEnumerable<string> sagaNames,
        TimeProvider? clock = null, SagaSendRetryPolicy? retryPolicy = null, Route66Metrics? metrics = null,
        IReadOnlyDictionary<string, (string? Endpoint, int StateVersion)>? mappings = null, SagaContracts? contracts = null,
        TimeSpan? resendInterval = null, SagaDeadlinePolicy? deadlinePolicy = null, SagaReadLimits? readLimits = null)
    {
        HandledMessageIdsToKeep = handledMessageIdsToKeep;
        Source = source;
        SagaNames = new HashSet<string>(sagaNames, StringComparer.Ordinal);
        Clock = clock ?? TimeProvider.System;
        SendRetryPolicy = retryPolicy;
        DeadlinePolicy = deadlinePolicy ?? SagaDeadlinePolicy.Default;
        ReadLimits = readLimits ?? SagaReadLimits.Default;
        Metrics = SagaMetrics.For(metrics ?? Route66Metrics.Shared);
        _mappings = mappings;
        Contracts = contracts ?? new SagaContracts();
        Worker = new WorkerProbe("sagas", resendInterval ?? DefaultResendInterval);
    }

    public int HandledMessageIdsToKeep { get; }
    public string Source { get; }
    public IReadOnlyCollection<string> SagaNames { get; }
    public TimeProvider Clock { get; }
    public SagaSendRetryPolicy? SendRetryPolicy { get; }
    public SagaDeadlinePolicy DeadlinePolicy { get; }
    public SagaReadLimits ReadLimits { get; }
    public SagaMetrics Metrics { get; }
    public WorkerProbe Worker { get; }
    public SagaContracts Contracts { get; }
    private readonly IReadOnlyDictionary<string, (string? Endpoint, int StateVersion)>? _mappings;
    public (string? Endpoint, int StateVersion) MappingFor(string sagaName) =>
        _mappings is not null && _mappings.TryGetValue(sagaName, out var mapping) ? mapping : (null, 1);
}
