using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Optional store support for finding pending messages owned by the current application.</summary>
public interface ISagaOutboxQuery
{
    /// <summary>
    /// Find sagas with unsent messages changed before <paramref name="changedBefore"/>.
    /// Match <paramref name="sagaNames"/> by ordinal equality before taking up to <paramref name="maxCount"/>
    /// results. An empty collection of names matches nothing.
    /// </summary>
    Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(
        IReadOnlyCollection<string> sagaNames,
        DateTimeOffset changedBefore,
        int maxCount,
        CancellationToken cancellationToken = default);
}
