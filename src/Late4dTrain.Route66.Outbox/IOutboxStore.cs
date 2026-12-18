using System.Data.Common;

namespace Late4dTrain.Route66.Outbox;

/// <summary>Optional owner-scoped availability and retention aggregates. Never claim or renew a lease here.</summary>
public interface IOutboxWorkQuery
{
    Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token);
}

/// <summary>The active provider session. Assign both properties to application commands inside the callback.</summary>
public interface IOutboxSession
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
}

/// <summary>One reservation for an incoming delivery or producer operation. Disposal rolls back uncommitted owned work.</summary>
public interface IOutboxTransaction : IAsyncDisposable
{
    /// <summary>Save the immediate batch, producer ledger and schedules atomically. Only commit owned transactions.</summary>
    Task CommitAsync(string? payload, string? operation, IReadOnlyList<OutboxSchedule> schedules, CancellationToken token);

    /// <summary>Stage cancellation of a pending schedule belonging to this reservation's owner.</summary>
    Task<bool> CancelAsync(string id, CancellationToken token);
}

/// <summary>A leased batch with a zero-based cursor identifying the next message to dispatch.</summary>
public sealed class OutboxBatch
{
    public OutboxBatch(string owner, string id, string leaseId, string payload, int nextIndex, DateTimeOffset? dueAt)
        : this(owner, id, leaseId, payload, nextIndex, dueAt, null) { }

    public OutboxBatch(string owner, string id, string leaseId, string payload, int nextIndex, DateTimeOffset? dueAt,
        string? recoveryData)
        : this(owner, id, leaseId, payload, nextIndex, dueAt, recoveryData, null) { }

    public OutboxBatch(string owner, string id, string leaseId, string payload, int nextIndex, DateTimeOffset? dueAt,
        string? recoveryData, string? attemptData)
    {
        Owner = owner;
        Id = id;
        LeaseId = leaseId;
        Payload = payload;
        NextIndex = nextIndex;
        DueAt = dueAt;
        RecoveryData = recoveryData;
        AttemptData = attemptData;
    }

    public string Owner { get; }
    public string Id { get; }
    public string LeaseId { get; }
    public string Payload { get; }
    public int NextIndex { get; }
    public DateTimeOffset? DueAt { get; }
    public string? RecoveryData { get; }
    /// <summary>An unresolved send by an earlier lease holder. Reconcile before publishing.</summary>
    public string? AttemptData { get; }
}

/// <summary>Optional lease extension and durable attempt tracking for protected dispatch.</summary>
public interface IOutboxLeaseStore : IOutboxStore
{
    /// <summary>
    /// Extend a live pending lease from the store's current time. Check owner, receipt, lease and the current
    /// cursor, which can differ from batch.NextIndex. When attemptData is supplied, also require no previous
    /// attempt and save this opaque marker atomically. Null keeps any marker. Return false on lost ownership.
    /// ClaimAsync returns an abandoned marker. Only AdvanceAsync and TryFailAsync clear it, in the same write.
    /// </summary>
    Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan leaseDuration, string? attemptData, CancellationToken token);
}

/// <summary>Outbox persistence shared by the receiving application's replicas. Payloads are opaque.</summary>
public interface IOutboxStore
{
    Task InitializeAsync(CancellationToken token);

    /// <summary>Reserve a receipt in a new transaction. Return null only for an already committed delivery.</summary>
    Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token);

    /// <summary>Lease a due batch, restricting the search to a specific receipt if supplied.</summary>
    Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token);

    /// <summary>Advance one position under the lease. Return false for stale writers. On completion discard the payload.</summary>
    Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token);

    /// <summary>Release the current lease after failure, retaining progress. Ignore stale leases.</summary>
    Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token);

    /// <summary>Remove at most maxCount completed receipts older than retention. Never purge pending batches.</summary>
    Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token);
}

/// <summary>Read-only historical lookup. Include committed pending work without reserving or extending retention.</summary>
public interface IOutboxReceiptLookup
{
    Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token);
}

/// <summary>For provider-specific proxies. Only available during an enrolled callback.</summary>
public interface IOutboxSessionAccessor
{
    T GetRequired<T>() where T : class;
}
