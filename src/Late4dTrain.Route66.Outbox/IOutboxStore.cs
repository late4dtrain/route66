using System.Data.Common;

namespace Late4dTrain.Route66.Outbox;

/// <summary>The active handler transaction. Assign both properties to application commands. Route66 owns its lifetime.</summary>
public interface IOutboxSession
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
}

/// <summary>Disposal without a commit rolls back the receipt, outgoing batch and enlisted writes.</summary>
public interface IOutboxTransaction : IAsyncDisposable
{
    /// <summary>Commit a pending batch, or a completed receipt when no messages were sent.</summary>
    Task CommitAsync(string? payload, CancellationToken token);
}

/// <summary>A leased batch with a zero-based cursor identifying the next message to dispatch.</summary>
public sealed class OutboxBatch
{
    public OutboxBatch(string owner, string id, string leaseId, string payload, int nextIndex)
    {
        Owner = owner;
        Id = id;
        LeaseId = leaseId;
        Payload = payload;
        NextIndex = nextIndex;
    }

    public string Owner { get; }
    public string Id { get; }
    public string LeaseId { get; }
    public string Payload { get; }
    public int NextIndex { get; }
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
