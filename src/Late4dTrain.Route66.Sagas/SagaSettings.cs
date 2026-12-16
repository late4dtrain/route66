using System;
using System.Collections.Generic;

namespace Late4dTrain.Route66.Sagas;

// Settings every saga shares, from Route66SagaOptions.
internal class SagaSettings
{
    public SagaSettings(int handledMessageIdsToKeep, string source, IEnumerable<string> sagaNames)
    {
        HandledMessageIdsToKeep = handledMessageIdsToKeep;
        Source = source;
        SagaNames = new HashSet<string>(sagaNames, StringComparer.Ordinal);
    }

    public int HandledMessageIdsToKeep { get; }
    public string Source { get; }
    public IReadOnlyCollection<string> SagaNames { get; }
}
