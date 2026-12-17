using System;
using System.Collections.Generic;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Sagas;

// Settings every saga shares, from Route66SagaOptions.
internal class SagaSettings
{
    public SagaSettings(int handledMessageIdsToKeep, string source, IEnumerable<string> sagaNames,
        TimeProvider? clock = null, SagaSendRetryPolicy? retryPolicy = null, Route66Metrics? metrics = null)
    {
        HandledMessageIdsToKeep = handledMessageIdsToKeep;
        Source = source;
        SagaNames = new HashSet<string>(sagaNames, StringComparer.Ordinal);
        Clock = clock ?? TimeProvider.System;
        SendRetryPolicy = retryPolicy;
        Metrics = SagaMetrics.For(metrics ?? Route66Metrics.Shared);
    }

    public int HandledMessageIdsToKeep { get; }
    public string Source { get; }
    public IReadOnlyCollection<string> SagaNames { get; }
    public TimeProvider Clock { get; }
    public SagaSendRetryPolicy? SendRetryPolicy { get; }
    public SagaMetrics Metrics { get; }
}
