using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Keyset paging for deadlines and completion markers. A null cutoff selects pending sends for inspection.</summary>
public interface ISagaMaintenanceQuery
{
    /// <summary>Return up to maxCount keys for the exact name, after the supplied exclusive key in provider order.
    /// With a cutoff, select only records whose non-null MaintenanceAt is at or before it.</summary>
    Task<IReadOnlyList<string>> FindMaintenanceKeysAsync(string sagaName, DateTimeOffset? dueBy,
        string? afterKey, int maxCount, CancellationToken cancellationToken = default);
}
