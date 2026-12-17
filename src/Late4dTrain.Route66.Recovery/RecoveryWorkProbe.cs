using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.Recovery;

/// <summary>Optional metadata aggregate over one owner, grouped by status and availability at the supplied UTC tick.</summary>
/// <remarks>Stores may omit future pending work and unexpired completion markers. Neither contributes to this observation.</remarks>
public interface IRecoveryWorkQuery
{
    Task<IReadOnlyList<RecoveryWorkGroup>> ReadWorkAsync(string owner, long now, CancellationToken token);
}

public sealed class RecoveryWorkGroup
{
    public RecoveryWorkGroup(RecoveryStatus status, bool available, long count, long oldestAvailableAt)
    {
        Status = status;
        Available = available;
        Count = count;
        OldestAvailableAt = oldestAvailableAt;
    }

    public RecoveryStatus Status { get; }
    public bool Available { get; }
    public long Count { get; }
    public long OldestAvailableAt { get; }
}

public sealed partial class RecoveryDispatcher : IWorkProbe
{
    internal WorkerProbe Worker { get; }
    string IWorkProbe.Kind => Worker.Kind;

    async Task<WorkSample?> IWorkProbe.ReadAsync(DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_store is not IRecoveryWorkQuery query) return null;

        // Expired leases are claimable. An unexpired completion marker is neither a retry nor a cleanup candidate.
        var rows = await query.ReadWorkAsync(_owner, now.UtcDateTime.Ticks, token);
        var ready = rows.Where(row => row.Available && row.Status is RecoveryStatus.Pending or RecoveryStatus.Leased);
        var expired = rows.Where(row => row.Available && row.Status == RecoveryStatus.Completed);
        var due = ready.Sum(row => row.Count);
        var oldest = First(ready);
        return new WorkSample
        {
            Due = due,
            OldestDue = oldest,
            EligibleRetries = due,
            OldestEligibleRetry = oldest,
            Expired = expired.Sum(row => row.Count),
            OldestExpired = First(expired),
            Quarantined = rows.Where(row => row.Status == RecoveryStatus.Quarantined).Sum(row => row.Count),
            Leased = rows.Where(row => row.Status == RecoveryStatus.Leased && !row.Available).Sum(row => row.Count)
        };

        static DateTimeOffset? First(IEnumerable<RecoveryWorkGroup> matches) =>
            matches.Select(row => (DateTimeOffset?)new DateTimeOffset(row.OldestAvailableAt, TimeSpan.Zero)).Min();
    }
}
