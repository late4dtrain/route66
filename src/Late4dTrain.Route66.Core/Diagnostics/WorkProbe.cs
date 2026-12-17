namespace Late4dTrain.Route66.Diagnostics;

/// <summary>A read-only observation of this provider's configured owner. Never invoked by metric callbacks.</summary>
public interface IWorkProbe
{
    /// <summary>A fixed application role, independent of message and customer data.</summary>
    string Kind { get; }

    /// <summary>Return null for unsupported storage. A failed read must never become a zero backlog.</summary>
    Task<WorkSample?> ReadAsync(DateTimeOffset now, CancellationToken token);
}

/// <summary>Counts describe shared storage, not replica-local activity. A null field has no observation.</summary>
public sealed class WorkSample
{
    public long? Due { get; init; }
    public DateTimeOffset? OldestDue { get; init; }
    public long? EligibleRetries { get; init; }
    public DateTimeOffset? OldestEligibleRetry { get; init; }
    /// <summary>Original deadline of the oldest outstanding overdue schedule, including delayed retries.</summary>
    public DateTimeOffset? OldestOverdueSchedule { get; init; }
    public long? Quarantined { get; init; }
    public long? Leased { get; init; }
    public long? Expired { get; init; }
    /// <summary>Time at which the oldest uncollected receipt became eligible for deletion.</summary>
    public DateTimeOffset? OldestExpired { get; init; }
    /// <summary>True when a bounded scan might have omitted work.</summary>
    public bool Estimated { get; init; }
}
